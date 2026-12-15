package ca.mesen.oos;

import android.app.PendingIntent;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.content.SharedPreferences;
import android.content.pm.ShortcutInfo;
import android.content.pm.ShortcutManager;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.Icon;
import android.media.AudioManager;
import android.net.Uri;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.text.TextUtils;
import android.util.Log;
import android.view.Gravity;
import android.view.InputDevice;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.View;
import android.view.ViewGroup;
import android.view.Window;
import android.view.WindowManager;
import android.widget.LinearLayout;
import android.widget.RelativeLayout;
import android.widget.TextView;
import android.widget.Toast;

import androidx.compose.ui.platform.ComposeView;

import org.json.JSONObject;
import org.libsdl.app.SDLActivity;
import org.libsdl.app.SDLControllerManager;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.Callable;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicBoolean;

public class MesenActivity extends SDLActivity implements OracleUi.Host {
    private static final String TAG = "MesenActivity";
    private static final String PREFS = "oracle";
    private static final String PREF_LAST_ROM = "last_rom";
    private static final String PREF_HUD = "keep_hud";
    private static final String PREF_FIT = "fill_screen";
    private static final String PREF_PLAY = "smooth_play";
    private static final String PREF_GPU = "gpu_blit";
    private static final String PREF_HOTKEYS = "capture_hotkeys";
    private static final String PREF_REC_HUD = "record_input_hud";
    private static final String PREF_REPLAY_BUF = "replay_buffer";
    private static final String PREF_TURBO_SPEED = "turbo_speed";
    private static final String PREF_R2_CAPTURE = "r2_capture_mode";
    private static final String PREF_TOUCH_MENU = "touch_menu";
    private static final String PREF_AUTO_RECOVERY = "auto_recovery";
    private static final String PREF_THEME = "ui_theme";
    private static final String HOME_SHORTCUT_ID = "oracle-open";
    private static final String HOME_SHORTCUT_PINNED = "ca.mesen.oos.HOME_SHORTCUT_PINNED";
    private static final String HOME_REQUEST_TOKEN = "home_request_token";
    private static final String ACTION_DUMP_PGO = "ca.mesen.oos.DUMP_PGO";

    private static final int TEXT_PRIMARY = Color.parseColor("#E6ECF2");
    private static final int BRAND_STONE = Color.parseColor("#B8AD96");
    private static final int TEAL = Color.parseColor("#63B3A0");

    private static MesenActivity sInstance;
    private static volatile boolean sUncaughtHandlerInstalled;

    private final Handler mHandler = new Handler(Looper.getMainLooper());
    private final FrameRateTracker mFrameRateTracker = new FrameRateTracker();
    private final FrameRateTracker mPresentRateTracker = new FrameRateTracker();

    // Keep runtime telemetry fresh even when the compact top HUD is hidden.
    private final Runnable mStatusPoller = new Runnable() {
        @Override
        public void run() {
            if (mDestroyed) {
                return;
            }
            if (!mUiVisible) {
                refreshHud();
            }
            mHandler.postDelayed(this, 1000);
        }
    };

    private LinearLayout mHud;
    private TextView mHudRom;
    private TextView mHudSocket;
    private TextView mHudLink;
    private TextView mRecBadge;
    private TextView mNoteView;
    private final Runnable mHideNote = () -> {
        if (mNoteView != null) {
            mNoteView.setVisibility(View.GONE);
        }
    };

    private StatusManifest mStatusManifest;
    private StatusWriter mStatusWriter;
    private CheckpointData mCheckpointData;
    private PlaySession.Jump mLastJump;
    private PresetData mPresetData;
    private List<PlaySession.Jump> mFeatureStates = Collections.emptyList();
    private Set<String> mPreviewAssets = Collections.emptySet();
    private OracleUi mUi;
    private ComposeView mUiView;
    private ComposeHost mComposeHost;

    private final ExecutorService mNativeControlExecutor = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "oos-native-ctrl");
        t.setDaemon(true);
        return t;
    });
    private final ExecutorService mBgExecutor = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "oos-activity-bg");
        t.setDaemon(true);
        return t;
    });

    private volatile boolean mDestroyed;
    private volatile boolean mNativeReady;
    private volatile boolean mUiVisible;
    private volatile boolean mProgressionBusy;
    private boolean mStickyFast;
    private int mUiHatY;
    private int mUiHatX;
    private volatile boolean mKeepHud;
    private volatile boolean mFillScreen;
    private volatile boolean mSmoothPlay;
    private volatile boolean mPreferGpu;
    private volatile boolean mCaptureHotkeys = true;
    private volatile boolean mR2CaptureMode = false;
    private volatile boolean mRecordInputHud;
    private volatile boolean mReplayBufferEnabled;
    private volatile boolean mTouchMenu = false;
    private volatile boolean mAutoRecovery = true;
    private volatile String mThemeId = "twilight";
    private final CrashRecovery mCrashRecovery = new CrashRecovery();
    private volatile String mLastJumpLabel = "";
    private final AtomicBoolean mRecoveryInProgress = new AtomicBoolean(false);
    private final Object mRomHashLock = new Object();
    private String mCachedRomHashKey = "";
    private String mCachedRomSha256 = "";
    private volatile int mOverlayMask;
    private boolean mFastForwardHeld;
    private boolean mFastForwardKeyHeld;
    private boolean mFastForwardTriggerHeld;
    private volatile int mTurboSpeed = FrameRateTracker.DEFAULT_TURBO_SPEED;

    private final Object mCaptureLock = new Object();
    private final TestingTools mTestingTools = new TestingTools((addrs, vals) -> {
        if (mNativeReady && !mDestroyed) {
            MesenNative.setRamCheats(addrs, vals);
        }
    });
    private volatile long mVideoStartElapsedMs;
    private volatile StudySessionRecorder mStudySession;
    private volatile Double mLastObservedFps;
    private volatile Double mLastPresentFps;
    private volatile boolean mPausedState;
    private final AtomicBoolean mStudyTickPending = new AtomicBoolean(false);
    private final AtomicBoolean mHudPollPending = new AtomicBoolean(false);
    private final Runnable mStudyTicker = new Runnable() {
        @Override
        public void run() {
            if (mDestroyed) {
                return;
            }
            StudySessionRecorder rec = mStudySession;
            if (rec == null || !rec.isActive()) {
                return;
            }
            final boolean pausedOrMenu = mUiVisible || mPausedState;
            final Double fpsSnapshot = mLastObservedFps;
            final Double presentFpsSnapshot = mLastPresentFps;
            if (!mBgExecutor.isShutdown() && mStudyTickPending.compareAndSet(false, true)) {
                mBgExecutor.execute(() -> {
                    try {
                        if (!mDestroyed) {
                            synchronized (mCaptureLock) {
                                StudySessionRecorder cur = mStudySession;
                                if (cur != null && cur.isActive()) {
                                    cur.tick(pausedOrMenu, fpsSnapshot, presentFpsSnapshot);
                                }
                            }
                            final boolean videoActive = isVideoRecording();
                            mHandler.post(() -> {
                                if (!mDestroyed) {
                                    updateRecBadgeUi(videoActive);
                                }
                            });
                        }
                    } finally {
                        mStudyTickPending.set(false);
                    }
                });
            }
            mHandler.postDelayed(this, 250L);
        }
    };
    private boolean mL2MenuKeyHeld;
    private boolean mL2MenuTriggerHeld;
    private boolean mL2MenuDown;
    private boolean mR2CaptureKeyHeld;
    private boolean mR2CaptureTriggerHeld;
    private boolean mR2CaptureHeld;
    private boolean mR2CaptureHoldFired;
    private final Runnable mR2HoldRunnable = () -> {
        if (mR2CaptureHeld && !mUiVisible && mCaptureHotkeys && mR2CaptureMode && !mDestroyed) {
            mR2CaptureHoldFired = true;
            triggerToggleVideoFromHotkey();
        }
    };
    private boolean mPendingStartVideo;
    private boolean mPendingScreenshot;
    private boolean mPendingDumpReplay;
    private Boolean mPendingReplayBuffer;
    private Integer mPendingOverlayMask;
    private String mPendingBugSnapshotCategory;
    private String mPendingStudyCmd;
    private String mPendingStudyTag;
    private String mPendingStudyNote;
    private volatile String mPendingBootRom;
    private volatile boolean mPendingBootForceSrm;

    private boolean mHomeReceiverRegistered;
    private boolean mPgoDumpReceiverRegistered;
    private String mHomeRequestToken;

    private final BroadcastReceiver mHomeReceiver = new BroadcastReceiver() {
        @Override
        public void onReceive(Context context, Intent intent) {
            if (HOME_SHORTCUT_PINNED.equals(intent.getAction()) && mHomeRequestToken != null
                    && mHomeRequestToken.equals(intent.getStringExtra(HOME_REQUEST_TOKEN))) {
                mHomeRequestToken = null;
                Toast.makeText(MesenActivity.this, R.string.home_added, Toast.LENGTH_LONG).show();
            }
        }
    };

    private final BroadcastReceiver mPgoDumpReceiver = new BroadcastReceiver() {
        @Override
        public void onReceive(Context context, Intent intent) {
            if (!ACTION_DUMP_PGO.equals(intent.getAction()) || !mNativeReady) {
                return;
            }
            try {
                MesenNative.dumpPgoProfile();
            } catch (UnsatisfiedLinkError ignored) {
            }
        }
    };

    @Override
    protected String[] getLibraries() {
        return new String[] { "SDL2", "main" };
    }

    private static String resolveIntentRom(Intent intent) {
        if (intent == null) {
            return null;
        }
        String rom = intent.getStringExtra("rom");
        if (rom != null && !rom.isEmpty()) {
            return rom;
        }
        Uri data = intent.getData();
        if (data != null && data.getPath() != null && !data.getPath().isEmpty()) {
            return data.getPath();
        }
        return null;
    }

    @Override
    protected String[] getArguments() {
        mPendingBootRom = null;
        mPendingBootForceSrm = false;
        Intent intent = getIntent();
        boolean forceSrm = intent != null && intent.getBooleanExtra("force_srm", false);
        String intentRom = resolveIntentRom(intent);
        if (intentRom != null) {
            rememberRom(intentRom);
            seedBatterySave(intentRom, forceSrm);
            return new String[] { intentRom };
        }
        String last = getSharedPreferences(PREFS, MODE_PRIVATE).getString(PREF_LAST_ROM, null);
        if (last != null && new File(last).isFile()) {
            seedBatterySave(last, forceSrm);
            return new String[] { last };
        }
        return new String[0];
    }

    @Override
    protected void onCreate(android.os.Bundle savedInstanceState) {
        sInstance = this;
        super.onCreate(savedInstanceState);
        applyImmersive();
        requestPlaybackFocus();
        mStatusManifest = new StatusManifest(this);
        mStatusWriter = new StatusWriter(rawJson -> mStatusManifest.write(new JSONObject(rawJson)));
        String warpsJson = readAssetText(CheckpointData.WARPS_ASSET);
        mCheckpointData = CheckpointData.parse(
                readAssetText(CheckpointData.CHECKPOINTS_ASSET),
                warpsJson);
        mPresetData = PresetData.parse(
                readAssetText(PresetData.PRESETS_ASSET),
                mCheckpointData,
                warpsJson);
        mFeatureStates = PlaySession.savestateJumps(
                readAssetText("oracle/save_state_library.json"));
        String fieldsProblem = Inventory.installJson(readAssetText(SaveFields.ASSET));
        if (fieldsProblem != null) {
            Log.w("MesenOOS", fieldsProblem);
        }
        mPreviewAssets = listAssetNames("oracle/previews");
        SharedPreferences prefs = getSharedPreferences(PREFS, MODE_PRIVATE);
        mKeepHud = prefs.getBoolean(PREF_HUD, false);
        mFillScreen = prefs.getBoolean(PREF_FIT, false);
        mSmoothPlay = prefs.getBoolean(PREF_PLAY, true);
        mPreferGpu = prefs.getBoolean(PREF_GPU, true);
        mCaptureHotkeys = prefs.getBoolean(PREF_HOTKEYS, true);
        mR2CaptureMode = prefs.getBoolean(PREF_R2_CAPTURE, false);
        mRecordInputHud = prefs.getBoolean(PREF_REC_HUD, false);
        mReplayBufferEnabled = prefs.getBoolean(PREF_REPLAY_BUF, false);
        mTouchMenu = prefs.getBoolean(PREF_TOUCH_MENU, false);
        mAutoRecovery = prefs.getBoolean(PREF_AUTO_RECOVERY, true);
        mThemeId = prefs.getString(PREF_THEME, "twilight");
        installUncaughtCrashHandler();
        mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
        if (mThemeId == null || mThemeId.trim().isEmpty()) {
            mThemeId = "twilight";
        }
        mTurboSpeed = FrameRateTracker.sanitizeTurboSpeed(
                prefs.getInt(PREF_TURBO_SPEED, FrameRateTracker.DEFAULT_TURBO_SPEED));
        attachHud();
        attachOracleUi();
        applyIntentPrefs(getIntent());
        // Delay shade collapse until after SurfaceView binds.
        startNativeIfNeeded();
        mHandler.post(this::startNativeIfNeeded);
        for (int delayMs : new int[] {250, 500, 1000, 2000, 4000}) {
            mHandler.postDelayed(this::startNativeIfNeeded, delayMs);
        }
        mHandler.postDelayed(this::collapseNotificationShade, 600);
        mHandler.postDelayed(this::markNativeReady, 1200);
        mHandler.postDelayed(this::refreshHud, 1500);
        mHandler.postDelayed(this::hideHudBar, 4500);
        keepVisibleScreenOn();
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
            try {
                getWindow().setSustainedPerformanceMode(true);
            } catch (Exception ignored) {
            }
        }
        registerPgoDumpReceiver();
    }

    @Override
    protected void onDestroy() {
        mDestroyed = true;
        if (sInstance == this) {
            sInstance = null;
        }
        clearCaptureHotkeys();
        mHandler.removeCallbacks(mStudyTicker);
        stopStudySessionIfActive("activity_destroy");
        stopRecordingIfActive(false);
        mHandler.removeCallbacksAndMessages(null);
        if (mStatusWriter != null) {
            mStatusWriter.shutdown();
        }
        mNativeControlExecutor.shutdown();
        mBgExecutor.shutdown();
        if (mHomeReceiverRegistered) {
            unregisterReceiver(mHomeReceiver);
            mHomeReceiverRegistered = false;
        }
        if (mPgoDumpReceiverRegistered) {
            unregisterReceiver(mPgoDumpReceiver);
            mPgoDumpReceiverRegistered = false;
        }
        mHomeRequestToken = null;
        if (mComposeHost != null) {
            mComposeHost.onDestroy();
        }
        super.onDestroy();
    }

    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (hasFocus) {
            applyImmersive();
            startNativeIfNeeded();
            mHandler.postDelayed(this::collapseNotificationShade, 300);
        }
    }

    @Override
    protected void onResume() {
        super.onResume();
        mPausedState = false;
        keepVisibleScreenOn();
        applyImmersive();
        startNativeIfNeeded();
        mHandler.postDelayed(this::collapseNotificationShade, 400);
        if (mComposeHost != null) {
            mComposeHost.onResume();
        }
        if (mNativeReady && mReplayBufferEnabled && !mBgExecutor.isShutdown()) {
            mBgExecutor.execute(this::syncReplayBuffer);
        }
    }

    @Override
    protected void onPause() {
        mPausedState = true;
        clearFastForward();
        clearCaptureHotkeys();
        clearMenuTriggerState();
        flushStudySessionIfActive();
        if (mComposeHost != null) {
            mComposeHost.onPause();
        }
        if (mNativeReady) {
            try {
                MesenNative.dumpPgoProfile();
            } catch (UnsatisfiedLinkError ignored) {
            }
        }
        super.onPause();
    }

    @Override
    protected void onStop() {
        mPausedState = true;
        clearFastForward();
        clearCaptureHotkeys();
        clearMenuTriggerState();
        mHandler.removeCallbacks(mStudyTicker);
        stopStudySessionIfActive("activity_stop");
        stopRecordingIfActive(true);
        if (mNativeReady) {
            try {
                MesenNative.dumpPgoProfile();
            } catch (UnsatisfiedLinkError ignored) {
            }
        }
        super.onStop();
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        applyIntentPrefs(intent);
        if (intent != null) {
            final boolean forceSrm = intent.getBooleanExtra("force_srm", false);
            String rom = resolveIntentRom(intent);
            if (rom == null && forceSrm) {
                rom = currentRomPath();
            }
            if (rom != null && !rom.isEmpty()) {
                final String targetRom = rom;
                if (mNativeReady) {
                    mBgExecutor.execute(() -> {
                        if (!mDestroyed && bootRom(targetRom, forceSrm)) {
                            mHandler.post(() -> {
                                if (!mDestroyed && mUi != null && mUi.isOpen()) {
                                    mUi.close();
                                }
                            });
                        }
                    });
                } else if (SDLActivity.mSDLThread != null) {
                    mPendingBootRom = targetRom;
                    mPendingBootForceSrm = forceSrm;
                }
            }
        }
    }

    @Override
    public void onBackPressed() {
        if (mUiVisible) {
            mUi.onBack();
        } else if (mTouchMenu) {
            openQuickMenu();
        }
    }

    @Override
    public boolean dispatchKeyEvent(KeyEvent event) {
        int code = event.getKeyCode();
        if (code == KeyEvent.KEYCODE_BUTTON_MODE) {
            if (event.getAction() == KeyEvent.ACTION_UP) {
                if (mUiVisible) {
                    mUi.onBack();
                } else {
                    openQuickMenu();
                }
            }
            return true;
        }
        if (code == KeyEvent.KEYCODE_BACK) {
            if (event.getAction() == KeyEvent.ACTION_UP) {
                if (mUiVisible) {
                    mUi.onBack();
                } else if (mTouchMenu) {
                    openQuickMenu();
                }
            }
            return true;
        }
        if (code == KeyEvent.KEYCODE_BUTTON_L2) {
            if (event.getAction() == KeyEvent.ACTION_DOWN) {
                if (event.getRepeatCount() == 0) {
                    mL2MenuKeyHeld = true;
                    updateL2MenuHeld();
                }
            } else if (event.getAction() == KeyEvent.ACTION_UP) {
                mL2MenuKeyHeld = false;
                updateL2MenuHeld();
            }
            return true;
        }
        if (mUiVisible) {
            // Keep SDL's pad state current so the game does not see a stuck button after closing.
            forwardPadToSdl(event);
            if (event.getAction() == KeyEvent.ACTION_DOWN) {
                mUi.onKey(code, event.getRepeatCount());
            }
            return true;
        }
        if (code == KeyEvent.KEYCODE_BUTTON_R2) {
            if (mR2CaptureMode) {
                if (mCaptureHotkeys) {
                    if (event.getAction() == KeyEvent.ACTION_DOWN) {
                        if (event.getRepeatCount() == 0) {
                            mR2CaptureKeyHeld = true;
                            updateR2CaptureHeld();
                        }
                    } else if (event.getAction() == KeyEvent.ACTION_UP) {
                        mR2CaptureKeyHeld = false;
                        updateR2CaptureHeld();
                    }
                }
                return true;
            }
            if (event.getAction() == KeyEvent.ACTION_DOWN) {
                setFastForwardKeyHeld(true);
            } else if (event.getAction() == KeyEvent.ACTION_UP) {
                setFastForwardKeyHeld(false);
            }
            return true;
        }
        if (mCaptureHotkeys) {
            if (code == KeyEvent.KEYCODE_BUTTON_THUMBR) {
                if (event.getAction() == KeyEvent.ACTION_DOWN && event.getRepeatCount() == 0) {
                    triggerScreenshotFromHotkey();
                }
                return true;
            }
            if (code == KeyEvent.KEYCODE_BUTTON_THUMBL) {
                if (event.getAction() == KeyEvent.ACTION_DOWN && event.getRepeatCount() == 0) {
                    triggerToggleVideoFromHotkey();
                }
                return true;
            }
        }
        return super.dispatchKeyEvent(event);
    }

    @Override
    public boolean dispatchGenericMotionEvent(MotionEvent event) {
        int source = event.getSource();
        if ((source & (InputDevice.SOURCE_JOYSTICK | InputDevice.SOURCE_GAMEPAD)) != 0) {
            float lTrigger = Math.max(
                    event.getAxisValue(MotionEvent.AXIS_LTRIGGER),
                    event.getAxisValue(MotionEvent.AXIS_BRAKE));
            mL2MenuTriggerHeld = mL2MenuTriggerHeld ? (lTrigger > 0.35f) : (lTrigger > 0.55f);
            updateL2MenuHeld();
        }
        if (mUiVisible) {
            if ((source & (InputDevice.SOURCE_JOYSTICK | InputDevice.SOURCE_DPAD
                    | InputDevice.SOURCE_GAMEPAD)) == 0) {
                return super.dispatchGenericMotionEvent(event);
            }
            SDLControllerManager.handleJoystickMotionEvent(event);
            int dirY = axisDir(event.getAxisValue(MotionEvent.AXIS_HAT_Y), event.getAxisValue(MotionEvent.AXIS_Y));
            if (dirY != 0 && dirY != mUiHatY) {
                mUi.onKey(dirY < 0 ? KeyEvent.KEYCODE_DPAD_UP : KeyEvent.KEYCODE_DPAD_DOWN, 0);
            }
            mUiHatY = dirY;
            int dirX = axisDir(event.getAxisValue(MotionEvent.AXIS_HAT_X), event.getAxisValue(MotionEvent.AXIS_X));
            if (dirX != 0 && dirX != mUiHatX) {
                mUi.onKey(dirX < 0 ? KeyEvent.KEYCODE_DPAD_LEFT : KeyEvent.KEYCODE_DPAD_RIGHT, 0);
            }
            mUiHatX = dirX;
            return true;
        }
        if ((source & (InputDevice.SOURCE_JOYSTICK | InputDevice.SOURCE_GAMEPAD)) != 0) {
            float trigger = Math.max(
                    event.getAxisValue(MotionEvent.AXIS_RTRIGGER),
                    event.getAxisValue(MotionEvent.AXIS_GAS));
            if (mR2CaptureMode) {
                setFastForwardTriggerHeld(false);
                if (mCaptureHotkeys) {
                    mR2CaptureTriggerHeld = mR2CaptureTriggerHeld ? (trigger > 0.35f) : (trigger > 0.55f);
                    updateR2CaptureHeld();
                } else {
                    mR2CaptureTriggerHeld = false;
                }
            } else {
                mR2CaptureTriggerHeld = false;
                setFastForwardTriggerHeld(trigger > 0.55f);
            }
        }
        return super.dispatchGenericMotionEvent(event);
    }

    public static void showPauseFromNative() {
        MesenActivity activity = sInstance;
        if (activity == null) {
            return;
        }
        activity.mHandler.post(activity::openQuickMenu);
    }

    private void attachHud() {
        if (mLayout == null) {
            return;
        }
        float dp = getResources().getDisplayMetrics().density;
        int padH = Math.round(10 * dp);
        int padV = Math.round(6 * dp);

        mHud = new LinearLayout(this);
        mHud.setOrientation(LinearLayout.VERTICAL);
        mHud.setBackgroundResource(R.drawable.hud_scrim);
        mHud.setPadding(padH, padV, padH, padV);
        mHud.setFocusable(false);
        mHud.setClickable(false);
        mHud.setVisibility(View.GONE);

        LinearLayout top = new LinearLayout(this);
        top.setOrientation(LinearLayout.HORIZONTAL);
        top.setGravity(Gravity.CENTER_VERTICAL);

        TextView brand = new TextView(this);
        brand.setText(R.string.hud_brand);
        brand.setTextColor(BRAND_STONE);
        brand.setTextSize(11);
        brand.setAllCaps(true);
        brand.setTypeface(Typeface.DEFAULT_BOLD);

        mHudRom = new TextView(this);
        mHudRom.setText(R.string.hud_waiting);
        mHudRom.setTextColor(TEXT_PRIMARY);
        mHudRom.setTextSize(11);
        mHudRom.setSingleLine(true);
        mHudRom.setEllipsize(TextUtils.TruncateAt.MIDDLE);
        LinearLayout.LayoutParams romLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f);
        romLp.setMarginStart(Math.round(12 * dp));

        mHudSocket = new TextView(this);
        mHudSocket.setText("tcp:" + StatusManifest.PORT);
        mHudSocket.setTextColor(TEAL);
        mHudSocket.setTextSize(10);
        mHudSocket.setTypeface(Typeface.MONOSPACE);

        top.addView(brand);
        top.addView(mHudRom, romLp);
        top.addView(mHudSocket);

        mHudLink = new TextView(this);
        mHudLink.setTextColor(TEAL);
        mHudLink.setTextSize(10);
        mHudLink.setTypeface(Typeface.MONOSPACE);
        mHudLink.setSingleLine(true);
        mHudLink.setEllipsize(TextUtils.TruncateAt.END);
        mHudLink.setVisibility(View.GONE);

        mHud.addView(top);
        mHud.addView(mHudLink);

        RelativeLayout.LayoutParams params = new RelativeLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        mLayout.addView(mHud, params);

        mRecBadge = new TextView(this);
        mRecBadge.setTextColor(Color.WHITE);
        mRecBadge.setTextSize(11);
        mRecBadge.setTypeface(Typeface.MONOSPACE, Typeface.BOLD);
        int rPadH = Math.round(8 * dp);
        int rPadV = Math.round(4 * dp);
        mRecBadge.setPadding(rPadH, rPadV, rPadH, rPadV);
        GradientDrawable badgeBg = new GradientDrawable();
        badgeBg.setColor(Color.argb(204, 158, 27, 27));
        badgeBg.setCornerRadius(6 * dp);
        mRecBadge.setBackground(badgeBg);
        mRecBadge.setFocusable(false);
        mRecBadge.setClickable(false);
        mRecBadge.setVisibility(View.GONE);
        RelativeLayout.LayoutParams recLp = new RelativeLayout.LayoutParams(
                ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        recLp.addRule(RelativeLayout.ALIGN_PARENT_TOP);
        recLp.addRule(RelativeLayout.ALIGN_PARENT_END);
        int rMargin = Math.round(8 * dp);
        recLp.setMargins(rMargin, rMargin, rMargin, rMargin);
        mLayout.addView(mRecBadge, recLp);
        applyTouchMenuState();
    }

    private void applyTouchMenuState() {
        final boolean enabled = mTouchMenu;
        View.OnClickListener listener = enabled ? v -> {
            if (mTouchMenu) {
                openQuickMenu();
            }
        } : null;
        if (mHud != null) {
            mHud.setOnClickListener(listener);
            mHud.setClickable(enabled);
        }
        if (mRecBadge != null) {
            mRecBadge.setOnClickListener(listener);
            mRecBadge.setClickable(enabled);
        }
    }

    private void attachOracleUi() {
        mComposeHost = new ComposeHost();
        mUiView = new ComposeView(this);
        mComposeHost.attach(mUiView);
        if (mLayout != null) {
            mComposeHost.tag(mLayout);
            mComposeHost.tag(mLayout.getRootView());
            mLayout.addView(mUiView, new RelativeLayout.LayoutParams(
                    ViewGroup.LayoutParams.MATCH_PARENT,
                    ViewGroup.LayoutParams.MATCH_PARENT));
        }
        mComposeHost.tag(getWindow().getDecorView());
        mUiView.setVisibility(View.GONE);
        mUiView.setFocusable(false);
        mUi = new OracleUi(this);
        mUi.install(mUiView);
    }

    private static int axisDir(float hat, float axis) {
        if (hat < -0.5f || axis < -0.6f) {
            return -1;
        }
        if (hat > 0.5f || axis > 0.6f) {
            return 1;
        }
        return 0;
    }

    private void openQuickMenu() {
        if (mUi == null || mUiVisible || mProgressionBusy) {
            return;
        }
        mUi.openMenu();
    }

    // ---- OracleUi.Host ---------------------------------------------------

    @Override
    public boolean nativeReady() {
        return mNativeReady && !mDestroyed;
    }

    @Override
    public File[] romRoots() {
        return new File[] {
                new File(getFilesDir(), "Roms"),
                getFilesDir(),
                getExternalFilesDir(null),
                new File("/storage/emulated/0/Android/data/ca.mesen.oos/files"),
                new File("/storage/emulated/0/OracleOfSecrets")
        };
    }

    @Override
    public File[] playtestRoots() {
        File ext = getExternalFilesDir(null);
        return new File[] {
                ext != null ? new File(ext, PlaytestShortcuts.FOLDER_NAME) : null,
                new File("/storage/emulated/0/Android/data/ca.mesen.oos/files", PlaytestShortcuts.FOLDER_NAME),
                new File(getFilesDir(), PlaytestShortcuts.FOLDER_NAME)
        };
    }

    @Override
    public PlaytestShortcuts.LaunchResult launchPlaytestShortcut(PlaytestShortcuts.Card card) {
        if (card != null) {
            mLastJumpLabel = "playtest:" + card.title;
        }
        ensureHealthyBeforeAction();
        mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
        PlaytestShortcuts.LaunchResult result = PlaytestShortcuts.launchCard(card, new PlaytestShortcuts.Launcher() {
            @Override
            public String currentRomPath() {
                return MesenActivity.this.currentRomPath();
            }

            @Override
            public File[] romRoots() {
                return MesenActivity.this.romRoots();
            }

            @Override
            public File savesDir() {
                return MesenActivity.this.savesDir();
            }

            @Override
            public boolean bootRom(String path) {
                return MesenActivity.this.bootRom(path);
            }

            @Override
            public boolean loadStateFile(String path) {
                return mNativeReady && !mDestroyed && path != null && MesenNative.loadStateFile(path);
            }

            @Override
            public boolean writeSram(byte[] data) {
                if (!mNativeReady || mDestroyed || data == null) {
                    return false;
                }
                int written = 0;
                for (int i = 0; i < data.length; i++) {
                    if (!MesenNative.writeSram(i, data[i] & 0xFF)) {
                        break;
                    }
                    written++;
                }
                return written > 0;
            }

            @Override
            public void settleAfterRomLoad() {
                try {
                    Thread.sleep(150);
                } catch (InterruptedException ignored) {
                    Thread.currentThread().interrupt();
                }
            }
        });
        mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
        return result;
    }

    @Override
    public String currentRomPath() {
        String last = getSharedPreferences(PREFS, MODE_PRIVATE).getString(PREF_LAST_ROM, null);
        if (last != null && new File(last).isFile()) {
            return last;
        }
        if (mNativeReady && !mDestroyed) {
            try {
                String raw = MesenNative.statusJson(false);
                if (raw != null && !raw.isEmpty()) {
                    String path = new JSONObject(raw).optString("romPath", "");
                    if (!path.isEmpty() && new File(path).isFile()) {
                        return path;
                    }
                }
            } catch (Exception ignored) {
            }
        }
        return null;
    }

    @Override
    public String currentRomSha256() {
        String path = currentRomPath();
        if (path == null || path.isEmpty()) {
            return "";
        }
        File file = new File(path);
        if (!file.isFile()) {
            return "";
        }
        String key = file.getPath() + "|" + file.length() + "|" + file.lastModified();
        synchronized (mRomHashLock) {
            if (key.equals(mCachedRomHashKey) && !mCachedRomSha256.isEmpty()) {
                return mCachedRomSha256;
            }
        }
        String sha = PlaytestShortcuts.sha256Hex(file);
        synchronized (mRomHashLock) {
            mCachedRomHashKey = key;
            mCachedRomSha256 = sha;
        }
        return sha;
    }

    @Override
    public String currentRomBuild() {
        String path = currentRomPath();
        if (path == null || path.isEmpty()) {
            return "";
        }
        File file = new File(path);
        return file.isFile() ? RomLibrary.buildId(file) : "";
    }

    @Override
    public String themeId() {
        return mThemeId;
    }

    @Override
    public void setThemeId(String id) {
        if (id == null || id.trim().isEmpty()) {
            return;
        }
        mThemeId = id.trim();
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putString(PREF_THEME, mThemeId).apply();
    }

    @Override
    public String batterySaveLabel(File rom) {
        if (BatterySaveSeed.target(rom, savesDir()).isFile()) {
            return "Save";
        }
        File sidecar = BatterySaveSeed.sidecar(rom);
        return sidecar != null && sidecar.isFile() ? "Test save" : "";
    }

    @Override
    public String romSourceLabel(File rom) {
        return romSource(rom);
    }

    @Override
    public File statesDir() {
        if (mNativeReady) {
            String path = MesenNative.saveStatePath(1);
            if (path != null && !path.isEmpty()) {
                File parent = new File(path).getParentFile();
                if (parent != null) {
                    return parent;
                }
            }
        }
        return new File(getFilesDir(), "SaveStates");
    }

    @Override
    public File savesDir() {
        return new File(getFilesDir(), "Saves");
    }

    @Override
    public File capturesDir() {
        return MediaCapture.capturesRoot(getExternalFilesDir(null), getFilesDir());
    }

    @Override
    public List<MediaCapture.CaptureItem> recentCaptures() {
        return MediaCapture.listRecent(capturesDir(), oracleArtifactRoot(), 24);
    }

    private android.content.pm.PackageInfo packageInfo() {
        try {
            return getPackageManager().getPackageInfo(getPackageName(), 0);
        } catch (Exception e) {
            return null;
        }
    }

    /** oos-artifact/1 root: <external files>/Oracle (shared conventions §3.5). */
    private File oracleArtifactRoot() {
        return OracleArtifacts.root(getExternalFilesDir(null), getFilesDir());
    }

    @Override
    public String takeScreenshot() {
        if (!mNativeReady || mDestroyed) {
            return "Emulator is still starting";
        }
        synchronized (mCaptureLock) {
            File dir = MediaCapture.screenshotsDir(capturesDir());
            File out = MediaCapture.nextMediaFile(dir, romDisplayName(), "png", System.currentTimeMillis());
            if (out == null || !MesenNative.takeScreenshot(out.getAbsolutePath()) || !out.isFile() || out.length() == 0) {
                return "Screenshot failed (no frame ready)";
            }
            MediaGallery.publish(this, out, false);
            return "Saved screenshot: " + out.getName();
        }
    }

    @Override
    public boolean isVideoRecording() {
        return mNativeReady && !mDestroyed && MesenNative.isVideoRecording();
    }

    @Override
    public long videoRecordingElapsedSeconds() {
        if (!isVideoRecording()) {
            return 0L;
        }
        long start = mVideoStartElapsedMs;
        if (start <= 0L) {
            return 0L;
        }
        return Math.max(0L, (SystemClock.elapsedRealtime() - start) / 1000L);
    }

    @Override
    public String toggleVideoRecording() {
        if (!mNativeReady || mDestroyed) {
            return "Emulator is still starting";
        }
        synchronized (mCaptureLock) {
            if (isStudySessionActiveLocked()) {
                return "Study Session active — stop it from Capture menu first";
            }
            if (MesenNative.isVideoRecording()) {
                return stopRecordingLocked(true);
            }
            File dir = MediaCapture.videosDir(capturesDir());
            File out = MediaCapture.nextMediaFile(dir, romDisplayName(), "mp4", System.currentTimeMillis());
            if (out == null || !MesenNative.startVideoRecording(out.getAbsolutePath(), mRecordInputHud, false)) {
                return "Failed to start MP4 video recorder";
            }
            mVideoStartElapsedMs = SystemClock.elapsedRealtime();
            mHandler.post(() -> {
                if (!mDestroyed) {
                    updateRecBadgeUi(true);
                }
            });
            return "Recording MP4: " + out.getName();
        }
    }

    @Override
    public boolean isStudySessionActive() {
        StudySessionRecorder rec = mStudySession;
        return mNativeReady && !mDestroyed && rec != null && rec.isActive();
    }

    @Override
    public String studySessionSummary() {
        StudySessionRecorder rec = mStudySession;
        if (rec == null || !rec.isActive()) {
            return "";
        }
        StudySessionRecorder.SessionStatus st = rec.status();
        return String.format(Locale.US, "Seg #%d · %s · %d marks · %d anom",
                st.segmentIndex, MediaCapture.formatDuration(st.elapsedSeconds),
                st.bookmarkCount, st.anomalyCount);
    }

    @Override
    public String toggleStudySession() {
        if (!mNativeReady || mDestroyed) {
            return "Emulator is still starting";
        }
        synchronized (mCaptureLock) {
            if (isStudySessionActiveLocked()) {
                mHandler.removeCallbacks(mStudyTicker);
                String msg = mStudySession.stop("manual");
                mStudySession = null;
                if (mReplayBufferEnabled && !MesenNative.isReplayBufferActive() && !mDestroyed) {
                    MesenNative.startReplayBuffer(20, mRecordInputHud);
                }
                mHandler.post(() -> {
                    if (!mDestroyed) {
                        updateRecBadgeUi(isVideoRecording());
                    }
                });
                return msg;
            }
            if (MesenNative.isVideoRecording()) {
                stopRecordingLocked(true);
            }
            if (MesenNative.isReplayBufferActive()) {
                MesenNative.stopReplayBuffer();
            }
            File sessionsRoot = StudySessionRecorder.sessionsDir(capturesDir());
            StudySessionRecorder recorder = new StudySessionRecorder(sessionsRoot, new StudySessionRecorder.Hooks() {
                @Override
                public boolean startVideoSegment(File mp4File) {
                    return MesenNative.startVideoRecording(mp4File.getAbsolutePath(), mRecordInputHud, false);
                }

                @Override
                public boolean stopVideoSegment() {
                    if (MesenNative.isVideoRecording()) {
                        String path = MesenNative.videoRecordingPath();
                        MesenNative.stopVideoRecording();
                        if (path != null && !path.isEmpty()) {
                            File out = new File(path);
                            if (out.isFile() && out.length() > 0) {
                                MediaGallery.publish(MesenActivity.this, out, true);
                            }
                        }
                    }
                    return true;
                }

                @Override
                public boolean saveState(File stateFile) {
                    return MesenNative.saveStateFile(stateFile.getAbsolutePath());
                }

                @Override
                public boolean saveScreenshot(File pngFile) {
                    return MesenNative.takeScreenshot(pngFile.getAbsolutePath());
                }

                @Override
                public String statusJson(boolean detailed) {
                    return MesenNative.statusJson(detailed);
                }

                @Override
                public int readByte(int addr) {
                    return MesenNative.readByte(addr);
                }

                @Override
                public String romPath() {
                    return currentRomPath();
                }

                @Override
                public String romDisplayName() {
                    return MesenActivity.this.romDisplayName();
                }
            });
            String res = recorder.start();
            if (!recorder.isActive()) {
                return res;
            }
            mStudySession = recorder;
            mHandler.removeCallbacks(mStudyTicker);
            mHandler.postDelayed(mStudyTicker, 250L);
            mHandler.post(() -> {
                if (!mDestroyed) {
                    updateRecBadgeUi(true);
                }
            });
            return res;
        }
    }

    @Override
    public String addStudyBookmark(String tag) {
        if (!mNativeReady || mDestroyed) {
            return "Emulator is still starting";
        }
        synchronized (mCaptureLock) {
            if (!isStudySessionActiveLocked()) {
                return "Start Study Session first (menu-only)";
            }
            return mStudySession.addBookmark(tag, "");
        }
    }

    private boolean isStudySessionActiveLocked() {
        return mStudySession != null && mStudySession.isActive();
    }

    private void flushStudySessionIfActive() {
        if (!mNativeReady) {
            return;
        }
        synchronized (mCaptureLock) {
            if (isStudySessionActiveLocked()) {
                mStudySession.flush();
            }
        }
    }

    private void stopStudySessionIfActive(String reason) {
        if (!mNativeReady) {
            return;
        }
        synchronized (mCaptureLock) {
            if (isStudySessionActiveLocked()) {
                mStudySession.stop(reason);
                mStudySession = null;
            }
        }
    }

    @Override
    public String captureBugSnapshot(String category) {
        if (!mNativeReady || mDestroyed) {
            return "Emulator is still starting";
        }
        synchronized (mCaptureLock) {
            File reports = MediaCapture.reportsDir(capturesDir());
            MediaCapture.BugSnapshotResult res = MediaCapture.writeBugSnapshot(
                    reports,
                    oracleArtifactRoot(),
                    romDisplayName(),
                    category,
                    "",
                    new MediaCapture.SnapshotHooks() {
                        @Override
                        public boolean saveScreenshot(File pngFile) {
                            return MesenNative.takeScreenshot(pngFile.getAbsolutePath());
                        }

                        @Override
                        public boolean saveState(File stateFile) {
                            return MesenNative.saveStateFile(stateFile.getAbsolutePath());
                        }

                        @Override
                        public boolean saveReplayVideo(File mp4File) {
                            return MesenNative.isReplayBufferActive()
                                    && MesenNative.dumpReplayBuffer(mp4File.getAbsolutePath());
                        }

                        @Override
                        public String statusJson() {
                            return MesenNative.statusJson(true);
                        }

                        @Override
                        public int readByte(int addr) {
                            return MesenNative.readByte(addr);
                        }

                        @Override
                        public String romPath() {
                            return currentRomPath();
                        }

                        @Override
                        public String appVersion() {
                            android.content.pm.PackageInfo info = packageInfo();
                            return info == null ? null : info.versionName;
                        }

                        @Override
                        @SuppressWarnings("deprecation")
                        public String appBuild() {
                            android.content.pm.PackageInfo info = packageInfo();
                            return info == null ? null : String.valueOf(info.versionCode);
                        }

                        @Override
                        public String deviceName() {
                            return Build.DEVICE;
                        }

                        @Override
                        public String romBuild() {
                            String path = currentRomPath();
                            return path == null ? null : RomLibrary.buildId(new File(path));
                        }
                    },
                    System.currentTimeMillis(),
                    mLastJump);
            return res.message;
        }
    }

    @Override
    public boolean isReplayBufferActive() {
        return mNativeReady && !mDestroyed && MesenNative.isReplayBufferActive();
    }

    @Override
    public int replayBufferedSeconds() {
        return mNativeReady && !mDestroyed ? MesenNative.replayBufferedSeconds() : 0;
    }

    @Override
    public String dumpReplayClip() {
        if (!mNativeReady || mDestroyed) {
            return "Emulator is still starting";
        }
        synchronized (mCaptureLock) {
            if (!MesenNative.isReplayBufferActive()) {
                return "Replay buffer is off — enable Replay buffer (20s) first";
            }
            File dir = MediaCapture.videosDir(capturesDir());
            File out = MediaCapture.nextMediaFile(dir, "replay_" + romDisplayName(), "mp4", System.currentTimeMillis());
            if (out == null || !MesenNative.dumpReplayBuffer(out.getAbsolutePath()) || !out.isFile() || out.length() == 0) {
                return "Replay buffer has no complete keyframe yet (wait ~2s)";
            }
            MediaGallery.publish(this, out, true);
            return "Saved 20s replay: " + out.getName();
        }
    }

    @Override
    public int debugOverlayMask() {
        return mNativeReady && !mDestroyed ? MesenNative.debugOverlayMask() : mOverlayMask;
    }

    @Override
    public String toggleDebugOverlayBit(int bit) {
        if (!mNativeReady || mDestroyed) {
            return "Emulator is still starting";
        }
        int cur = MesenNative.debugOverlayMask();
        int next = (cur ^ bit) & 0x07;
        mOverlayMask = next;
        MesenNative.setDebugOverlayMask(next);
        String name;
        switch (bit) {
            case 0x01: name = "Hitboxes & sprites"; break;
            case 0x02: name = "Dungeon collision"; break;
            case 0x04: name = "16x16 grid & seams"; break;
            default: name = "Overlay"; break;
        }
        return name + ": " + ((next & bit) != 0 ? "ON" : "OFF");
    }

    @Override
    public List<PlaySession.Jump> featureStates() {
        return mFeatureStates;
    }

    @Override
    public boolean loadFeatureState(String statePath) {
        if (!mNativeReady || mDestroyed) return false;
        File file = PlaySession.resolveStateFile(oracleLibraryRoot(), statePath);
        return file != null && file.isFile() && MesenNative.loadStateFile(file.getAbsolutePath());
    }

    private File oracleLibraryRoot() {
        File external = getExternalFilesDir(null);
        return new File(external != null ? external : getFilesDir(), "OracleLibrary");
    }

    @Override
    public Set<String> previewAssetNames() {
        return mPreviewAssets;
    }

    @Override
    public byte[] loadPreviewAsset(String fileName) {
        if (fileName == null || fileName.isEmpty() || fileName.contains("/") || fileName.contains("..")) {
            return null;
        }
        return readAssetBytes("oracle/previews/" + fileName);
    }

    @Override
    public int readWramByte(int address) {
        return mNativeReady && !mDestroyed ? MesenNative.readByte(address) : -1;
    }

    @Override
    public boolean writeWramByte(int address, int value) {
        return mNativeReady && !mDestroyed && MesenNative.writeByte(address, value);
    }

    @Override
    public boolean syncWramToSram() {
        if (!mNativeReady || mDestroyed) return false;
        try {
            Progression.syncSram(Progression.LIVE);
            return true;
        } catch (Progression.Failure f) {
            return false;
        }
    }

    @Override
    public TestingTools testingTools() {
        return mTestingTools;
    }

    @Override
    public int activeSaveSlot() {
        // -1 when $701FFE names no slot (no file loaded): SRAM writes refuse, the UI says so.
        return mNativeReady && !mDestroyed ? Progression.activeSlot(Progression.LIVE) : 1;
    }

    @Override
    public String saveStatePath(int slot) {
        return mNativeReady && !mDestroyed ? MesenNative.saveStatePath(slot) : null;
    }

    @Override
    public String toggleCheat(TestingTools.Cheat cheat) {
        return mTestingTools.toggleCheat(cheat, Inventory.LIVE);
    }

    @Override
    public String clearCheats() {
        return mTestingTools.clearAll(Inventory.LIVE);
    }

    @Override
    public String runLiveAction(TestingTools.LiveAction action) {
        return mTestingTools.runAction(action, Inventory.LIVE, this::stepFrames);
    }

    @Override
    public boolean loadCaptureState(File stateFile) {
        if (stateFile != null) {
            mLastJumpLabel = "savestate:" + stateFile.getName();
        }
        ensureHealthyBeforeAction();
        mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
        boolean loaded = mNativeReady && !mDestroyed && stateFile != null
                && MesenNative.loadStateFile(stateFile.getAbsolutePath());
        if (loaded) {
            mLastJump = new PlaySession.Jump("savestate:" + stateFile.getName(), stateFile.getName(),
                    "savestate", stateFile.getName(), "", stateFile.getName(), "", "");
            mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
        }
        return loaded;
    }

    @Override
    public boolean stepFrames(int frames) {
        return mNativeReady && !mDestroyed && MesenNative.stepFrames(frames);
    }

    @Override
    public CheckpointData checkpointData() {
        return mCheckpointData;
    }

    @Override
    public PresetData presetData() {
        return mPresetData;
    }

    @Override
    public String socketSummary() {
        if (mStatusManifest == null) {
            return "tcp://127.0.0.1:" + StatusManifest.PORT;
        }
        int agents = mStatusManifest.agentCount();
        String agentBit = agents > 0 ? (agents + " agents") : "adb-forward ready";
        return mStatusManifest.adbEndpoint() + " · " + agentBit;
    }

    @Override
    public void uiOpened() {
        if (mUiView == null) {
            return;
        }
        mUiVisible = true;
        mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
        mUiHatY = 0;
        mUiHatX = 0;
        clearFastForward();
        clearCaptureHotkeys();
        updateRecBadgeUi(false);
        mUiView.setVisibility(View.VISIBLE);
        setSurfaceFocusable(false);
        if (mHud != null) {
            mHud.animate().cancel();
            mHud.setVisibility(View.GONE);
        }
        if (mNativeReady) {
            mNativeControlExecutor.execute(() -> {
                if (mNativeReady && !mDestroyed && mUiVisible) {
                    MesenNative.pauseEmu();
                }
            });
        }
    }

    @Override
    public void uiClosed() {
        mUiVisible = false;
        mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
        mUiHatY = 0;
        mUiHatX = 0;
        if (mUiView != null) {
            mUiView.setVisibility(View.GONE);
        }
        if (mNativeReady) {
            mNativeControlExecutor.execute(() -> {
                if (mNativeReady && !mDestroyed && !mUiVisible) {
                    MesenNative.resumeEmu();
                }
            });
        }
        setSurfaceFocusable(true);
        updateFastForward();
        if (mKeepHud) {
            showHudBar();
        }
        refreshHud();
    }

    @Override
    public boolean bootRom(String path) {
        return bootRom(path, false);
    }

    private boolean bootRom(String path, boolean forceSrm) {
        if (!mNativeReady || mDestroyed) {
            return false;
        }
        mHandler.removeCallbacks(mStudyTicker);
        stopStudySessionIfActive("rom_switch");
        stopRecordingIfActive(true);
        String previousRom = currentRomPath();
        BatterySaveSeed.Status seeded = seedBatterySave(path, forceSrm);
        if (seeded == BatterySaveSeed.Status.SEEDED) {
            File sidecar = BatterySaveSeed.sidecar(new File(path));
            if (sidecar != null) {
                final String msg = (forceSrm ? "Force-loaded " : "Imported ") + sidecar.getName();
                mHandler.post(() -> {
                    if (!mDestroyed) {
                        Toast.makeText(this, msg, Toast.LENGTH_SHORT).show();
                    }
                });
            }
            if (forceSrm && isSameSaveTarget(previousRom, path)) {
                syncLiveSramFromFile(BatterySaveSeed.target(new File(path), savesDir()));
            }
        }
        if (!MesenNative.loadRom(path)) {
            return false;
        }
        mCrashRecovery.clearCrashFlag();
        mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
        rememberRom(path);
        applyTurboSpeed();
        applyPerformanceMode();
        if (mTestingTools.activeCheatCount() > 0) {
            mTestingTools.syncCheats(Inventory.LIVE);
        }
        if (mReplayBufferEnabled) {
            syncReplayBuffer();
        }
        if (mOverlayMask != 0) {
            MesenNative.setDebugOverlayMask(mOverlayMask);
        }
        // Warm ROM SHA1 cache off the main thread before refreshHud() runs.
        MesenNative.statusJson(false);
        mHandler.post(() -> {
            if (!mDestroyed) {
                refreshHud();
            }
        });
        return true;
    }

    @Override
    public void resetConsole() {
        if (mNativeReady) {
            MesenNative.resetEmu();
            mCrashRecovery.clearCrashFlag();
            mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
        }
    }

    @Override
    public boolean isStickyFastForward() {
        return mStickyFast;
    }

    @Override
    public void setStickyFastForward(boolean on) {
        mStickyFast = on;
        updateFastForward();
    }

    @Override
    public int turboSpeedPercent() {
        return mTurboSpeed;
    }

    @Override
    public String turboSpeedLabel() {
        return FrameRateTracker.turboSpeedLabel(mTurboSpeed);
    }

    @Override
    public void setTurboSpeedPercent(int percent) {
        int next = FrameRateTracker.sanitizeTurboSpeed(percent);
        if (next == mTurboSpeed && mNativeReady) {
            // Still push through in case ApplyHandheld reset the core value.
            applyTurboSpeed();
            return;
        }
        mTurboSpeed = next;
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putInt(PREF_TURBO_SPEED, next).apply();
        applyTurboSpeed();
        refreshHud();
    }

    @Override
    public int cycleTurboSpeed(int delta) {
        int next = FrameRateTracker.cycleTurboSpeed(mTurboSpeed, delta);
        setTurboSpeedPercent(next);
        return next;
    }

    @Override
    public boolean setting(String key) {
        switch (key) {
            case "hud": return mKeepHud;
            case "fit": return mFillScreen;
            case "play": return mSmoothPlay;
            case "gpu": return mPreferGpu;
            case "hotkeys": return mCaptureHotkeys;
            case "r2_capture": return mR2CaptureMode;
            case "rec_hud": return mRecordInputHud;
            case "replay": return mReplayBufferEnabled;
            case "touch_menu": return mTouchMenu;
            case "auto_recovery": return mAutoRecovery;
            default: return false;
        }
    }

    @Override
    public void setSetting(String key, boolean on) {
        switch (key) {
            case "hud":
                setKeepHud(on);
                if (mUiVisible && mHud != null) {
                    mHud.animate().cancel();
                    mHud.setVisibility(View.GONE);
                }
                break;
            case "fit": setFillScreen(on); break;
            case "play": setSmoothPlay(on); break;
            case "gpu": setPreferGpu(on); break;
            case "hotkeys": setCaptureHotkeys(on); break;
            case "r2_capture": setR2CaptureMode(on); break;
            case "rec_hud": setRecordInputHud(on); break;
            case "replay": setReplayBufferEnabled(on); break;
            case "touch_menu": setTouchMenu(on); break;
            case "auto_recovery": setAutoRecovery(on); break;
            default: break;
        }
    }

    @Override
    public void startCheckpoint(String id) {
        if (mCheckpointData == null) {
            return;
        }
        Progression.Checkpoint target = mCheckpointData.find(id);
        if (target != null) {
            mLastJumpLabel = "checkpoint:" + target.label;
            mLastJump = new PlaySession.Jump("checkpoint:" + target.id, target.id, "checkpoint",
                    target.label, "", "", target.id, "");
        }
        runProgression(target);
    }

    @Override
    public void startPreset(String id) {
        if (mPresetData == null) {
            return;
        }
        PresetData.Preset preset = mPresetData.find(id);
        if (preset == null || preset.checkpoint == null) {
            return;
        }
        mLastJumpLabel = "preset:" + preset.name;
        runProgression(preset.checkpoint);
    }

    @Override
    public void startWarp(Progression.Checkpoint target) {
        if (target == null) {
            return;
        }
        String kind = target.kind == Progression.Kind.AREA ? "warp-area" : "warp-entrance";
        String warpId = String.format(Locale.ROOT, "0x%02X", target.target & 0xFF);
        mLastJumpLabel = "warp:" + target.label;
        mLastJump = new PlaySession.Jump(kind + ":" + warpId, warpId, kind, target.label, "", "", "", warpId);
        runBlockingAction("Warping to " + target.label + "…",
                () -> Progression.warpOnly(target, Progression.LIVE));
    }

    @Override
    public void fallToDungeonRoom(int roomId) {
        String label = String.format(Locale.ROOT, "$%04X", roomId & 0xFFFF);
        mLastJumpLabel = "room:" + label;
        final int primeEntrance = findPrimeEntranceForRoom(roomId);
        runBlockingAction("Dropping into room " + label + "…",
                () -> Progression.fallToRoom(roomId, primeEntrance, Progression.LIVE));
    }

    private int findPrimeEntranceForRoom(int roomId) {
        if (mCheckpointData != null) {
            for (Progression.Checkpoint cp : mCheckpointData.checkpoints) {
                if (cp.kind == Progression.Kind.ENTRANCE && (cp.fallRoom == roomId || cp.room == roomId)) {
                    return cp.target;
                }
            }
            for (Progression.Checkpoint ent : mCheckpointData.entranceWarps) {
                if (ent.kind == Progression.Kind.ENTRANCE && ent.room == roomId) {
                    return ent.target;
                }
            }
        }
        return Progression.SAFE_INDOOR_ENTRANCE;
    }

    private void runProgression(final Progression.Checkpoint target) {
        if (target == null) {
            return;
        }
        runBlockingAction(getString(R.string.progression_running, target.label),
                () -> Progression.apply(target, Progression.LIVE));
    }

    private void runBlockingAction(String startToast, Callable<String> task) {
        if (mProgressionBusy || !mNativeReady || task == null) {
            return;
        }
        mProgressionBusy = true;
        Toast.makeText(this, startToast, Toast.LENGTH_SHORT).show();
        Thread worker = new Thread(() -> {
            String result;
            try {
                ensureHealthyBeforeAction();
                mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
                result = task.call();
                mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
            } catch (Exception e) {
                result = "Failed: " + (e.getMessage() != null ? e.getMessage() : e.getClass().getSimpleName());
            }
            final String finalResult = result;
            mHandler.post(() -> {
                mProgressionBusy = false;
                Log.i(TAG, "action: " + finalResult);
                Toast.makeText(this, finalResult, Toast.LENGTH_LONG).show();
            });
        }, "oos-progression");
        worker.setDaemon(true);
        worker.start();
    }

    @Override
    public void toast(String message) {
        if (message == null || message.isEmpty()) {
            return;
        }
        mHandler.post(() -> Toast.makeText(this, message, Toast.LENGTH_LONG).show());
    }

    @Override
    public void requestHomeShortcut() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) {
            toast(getString(R.string.home_unsupported));
            return;
        }
        try {
            ShortcutManager shortcuts = getSystemService(ShortcutManager.class);
            if (shortcuts == null || !shortcuts.isRequestPinShortcutSupported()) {
                toast(getString(R.string.home_unsupported));
                return;
            }
            if (!mHomeReceiverRegistered) {
                IntentFilter filter = new IntentFilter(HOME_SHORTCUT_PINNED);
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    registerReceiver(mHomeReceiver, filter, Context.RECEIVER_NOT_EXPORTED);
                } else {
                    registerReceiver(mHomeReceiver, filter);
                }
                mHomeReceiverRegistered = true;
            }
            Intent open = new Intent(Intent.ACTION_MAIN, null, this, MesenActivity.class);
            open.addCategory(Intent.CATEGORY_LAUNCHER);
            ShortcutInfo shortcut = new ShortcutInfo.Builder(this, HOME_SHORTCUT_ID)
                    .setShortLabel(getString(R.string.app_name))
                    .setIcon(Icon.createWithResource(this, R.mipmap.ic_launcher))
                    .setIntent(open)
                    .build();
            mHomeRequestToken = UUID.randomUUID().toString();
            Intent result = new Intent(HOME_SHORTCUT_PINNED).setPackage(getPackageName())
                    .putExtra(HOME_REQUEST_TOKEN, mHomeRequestToken);
            PendingIntent callback = PendingIntent.getBroadcast(this, 0, result,
                    PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE
                            | PendingIntent.FLAG_ONE_SHOT);
            if (shortcuts.requestPinShortcut(shortcut, callback.getIntentSender())) {
                toast(getString(R.string.home_requested));
            } else {
                mHomeRequestToken = null;
                toast(getString(R.string.home_unsupported));
            }
        } catch (RuntimeException e) {
            mHomeRequestToken = null;
            Log.w(TAG, "Home shortcut request failed", e);
            toast(getString(R.string.home_failed));
        }
    }

    private Set<String> listAssetNames(String dir) {
        try {
            String[] names = getAssets().list(dir);
            if (names == null || names.length == 0) {
                return Collections.emptySet();
            }
            return Collections.unmodifiableSet(new HashSet<>(Arrays.asList(names)));
        } catch (IOException e) {
            return Collections.emptySet();
        }
    }

    private byte[] readAssetBytes(String path) {
        try (InputStream in = getAssets().open(path)) {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buf = new byte[4096];
            int n;
            while ((n = in.read(buf)) > 0) {
                out.write(buf, 0, n);
            }
            return out.toByteArray();
        } catch (IOException e) {
            return null;
        }
    }

    private String readAssetText(String path) {
        byte[] bytes = readAssetBytes(path);
        if (bytes == null) {
            Log.w(TAG, "Missing asset " + path);
            return null;
        }
        return new String(bytes, StandardCharsets.UTF_8);
    }

    private void markNativeReady() {
        mNativeReady = true;
        mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
        applyPresentMode();
        applyTurboSpeed();
        applyPerformanceMode();
        applyPreferAccelerated();
        refreshHud();
        mHandler.removeCallbacks(mStatusPoller);
        mHandler.post(mStatusPoller);
        if (mKeepHud) {
            showHudBar();
        }
        Intent intent = getIntent();
        boolean romFromIntent = resolveIntentRom(intent) != null;
        if (mUi != null && !romFromIntent && mPendingBootRom == null && !mUiVisible) {
            mUi.openLibrary();
        }
        if (mPendingBootRom != null && !mBgExecutor.isShutdown()) {
            final String pendingRom = mPendingBootRom;
            final boolean pendingForce = mPendingBootForceSrm;
            mPendingBootRom = null;
            mPendingBootForceSrm = false;
            mBgExecutor.execute(() -> {
                if (!mDestroyed && bootRom(pendingRom, pendingForce)) {
                    mHandler.post(() -> {
                        if (!mDestroyed && mUi != null && mUi.isOpen()) {
                            mUi.close();
                        }
                    });
                }
            });
        }
        if (mOverlayMask != 0) {
            MesenNative.setDebugOverlayMask(mOverlayMask);
        }
        if (mReplayBufferEnabled && !mBgExecutor.isShutdown()) {
            mHandler.postDelayed(() -> {
                if (!mDestroyed && !mBgExecutor.isShutdown()) {
                    mBgExecutor.execute(this::syncReplayBuffer);
                }
            }, 350);
        }
        if (mPendingStartVideo || mPendingScreenshot || mPendingDumpReplay
                || mPendingReplayBuffer != null || mPendingOverlayMask != null
                || mPendingBugSnapshotCategory != null || mPendingStudyCmd != null) {
            mHandler.postDelayed(this::dispatchPendingCaptureActions, 400);
        }
    }

    private void keepVisibleScreenOn() {
        Window window = getWindow();
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON
                | WindowManager.LayoutParams.FLAG_TURN_SCREEN_ON
                | WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED
                | WindowManager.LayoutParams.FLAG_DISMISS_KEYGUARD);
        window.getDecorView().setKeepScreenOn(true);
        if (Build.VERSION.SDK_INT >= 27) {
            setShowWhenLocked(true);
            setTurnScreenOn(true);
        }
        try {
            android.app.KeyguardManager km =
                    (android.app.KeyguardManager) getSystemService(KEYGUARD_SERVICE);
            if (km != null && Build.VERSION.SDK_INT >= 26) {
                km.requestDismissKeyguard(this, null);
            }
        } catch (RuntimeException ignored) {
        }
    }

    private void applyImmersive() {
        Window window = getWindow();
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON
                | WindowManager.LayoutParams.FLAG_FULLSCREEN);
        View decor = window.getDecorView();
        int flags = View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                | View.SYSTEM_UI_FLAG_FULLSCREEN
                | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN
                | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION
                | View.SYSTEM_UI_FLAG_LAYOUT_STABLE;
        decor.setSystemUiVisibility(flags);
        if (Build.VERSION.SDK_INT >= 28) {
            WindowManager.LayoutParams lp = window.getAttributes();
            lp.layoutInDisplayCutoutMode =
                    WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;
            window.setAttributes(lp);
        }
    }

    /** Best-effort collapse of the notification shade during adb sessions. */
    private void collapseNotificationShade() {
        try {
            Object statusBar = getSystemService("statusbar");
            if (statusBar == null) {
                return;
            }
            java.lang.reflect.Method collapse = statusBar.getClass()
                    .getMethod(Build.VERSION.SDK_INT >= 17 ? "collapsePanels" : "collapse");
            collapse.invoke(statusBar);
        } catch (ReflectiveOperationException | RuntimeException ignored) {
        }
    }

    private void registerPgoDumpReceiver() {
        if (mPgoDumpReceiverRegistered) {
            return;
        }
        IntentFilter filter = new IntentFilter(ACTION_DUMP_PGO);
        if (Build.VERSION.SDK_INT >= 33) {
            registerReceiver(mPgoDumpReceiver, filter, Context.RECEIVER_NOT_EXPORTED);
        } else {
            registerReceiver(mPgoDumpReceiver, filter);
        }
        mPgoDumpReceiverRegistered = true;
    }

    private void showHudBar() {
        if (mHud == null || mUiVisible) {
            return;
        }
        mHud.setVisibility(View.VISIBLE);
        mHud.animate().alpha(1f).setDuration(180).start();
    }

    private void hideHudBar() {
        if (mHud == null || mKeepHud) {
            return;
        }
        mHud.animate().alpha(0f).setDuration(350).withEndAction(() -> {
            if (!mKeepHud) {
                mHud.setVisibility(View.GONE);
            }
        }).start();
    }

    private void refreshHud() {
        if (!mNativeReady || mDestroyed || mHudRom == null || mBgExecutor.isShutdown()) {
            return;
        }
        if (!mHudPollPending.compareAndSet(false, true)) {
            return;
        }
        final boolean keepHud = mKeepHud;
        final boolean fastForwardHeld = mFastForwardHeld;
        final boolean smoothPlay = mSmoothPlay;
        final boolean preferGpu = mPreferGpu;
        final int turboSpeed = mTurboSpeed;
        final StatusManifest manifest = mStatusManifest;
        final StatusWriter statusWriter = mStatusWriter;
        mBgExecutor.execute(() -> {
            try {
                if (!mNativeReady || mDestroyed) {
                    return;
                }
                JSONObject json = new JSONObject(MesenNative.statusJson(keepHud));
                String rom = json.optString("rom", "");
                String romText = rom.isEmpty() ? getString(R.string.hud_waiting) : rom;
                String socket = json.optString("socket", "tcp:" + StatusManifest.PORT);
                boolean pad = json.optBoolean("pad", false);
                String sha1 = json.optString("sha1", "");
                boolean paused = json.optBoolean("paused", false);
                Double observedFps = mFrameRateTracker.sample(
                        rom, json.optLong("frames", -1), paused,
                        SystemClock.elapsedRealtime());
                mLastObservedFps = observedFps;
                mPausedState = paused;
                Double presentFps = mPresentRateTracker.sample(
                        rom, json.optLong("renderPresents", -1), paused,
                        SystemClock.elapsedRealtime());
                mLastPresentFps = presentFps;
                String performance = performanceLabel(paused, observedFps);
                if (json.optBoolean("fastForward", fastForwardHeld)) {
                    performance += " · " + FrameRateTracker.formatFastForwardLabel(observedFps)
                            + " " + FrameRateTracker.turboSpeedLabel(turboSpeed);
                }
                if (json.optBoolean("performanceMode", smoothPlay)) {
                    performance += " · SMOOTH";
                }
                if (json.optBoolean("renderAccelerated", false)) {
                    performance += " · GPU";
                } else if (json.optBoolean("preferAccelerated", preferGpu)) {
                    performance += " · SW";
                }
                String presentLabel = FrameRateTracker.formatPresentLabel(presentFps);
                if (presentLabel != null) {
                    performance += " · " + presentLabel;
                }
                String romId = FrameRateTracker.romIdentityLabel(sha1);
                if (romId != null) {
                    performance += " · " + romId;
                }
                json.put("observedFps", observedFps == null ? JSONObject.NULL : observedFps);
                json.put("presentFps", presentFps == null ? JSONObject.NULL : presentFps);
                json.put("observedFpsState",
                        paused ? (observedFps == null ? "paused" : "last_running")
                                : (observedFps == null ? "measuring" : "live"));
                int agents = manifest != null ? manifest.cachedAgentCount() : 0;
                String endpoint = manifest != null ? manifest.adbEndpoint() : socket;
                String agentBit = agents > 0 ? (agents + " agents") : "ready";
                String socketText = socket + (pad ? " · pad" : " · no pad");
                String linkText = endpoint + "  ·  " + modeLabel(json)
                        + "  ·  " + performance + "  ·  " + agentBit;
                boolean recording = json.optBoolean("recording", false);
                if (statusWriter != null) {
                    statusWriter.enqueue(json);
                }
                if (mAutoRecovery && !mProgressionBusy && !mUiVisible && !mRecoveryInProgress.get()) {
                    CrashRecovery.Sample sample = new CrashRecovery.Sample(
                            SystemClock.elapsedRealtime(),
                            json.optLong("frames", -1L),
                            json.optInt("snesFrame", -1),
                            json.optInt("mode", -1),
                            json.optInt("sub", -1),
                            json.optInt("indoor", 0),
                            json.optInt("room", 0),
                            json.optInt("area", 0),
                            json.optInt("linkX", 0),
                            json.optInt("linkY", 0),
                            json.optInt("health", 0),
                            paused,
                            !rom.isEmpty(),
                            mUiVisible);
                    CrashRecovery.Trigger trigger = mCrashRecovery.observe(sample);
                    if (trigger != null) {
                        triggerAutoCrashRecovery(trigger);
                    }
                }
                mHandler.post(() -> {
                    if (mDestroyed) {
                        return;
                    }
                    if (mHudRom != null) {
                        mHudRom.setText(romText);
                    }
                    if (mHudSocket != null) {
                        mHudSocket.setText(socketText);
                    }
                    if (mHudLink != null) {
                        mHudLink.setText(linkText);
                        mHudLink.setVisibility(mKeepHud ? View.VISIBLE : View.GONE);
                    }
                    updateRecBadgeUi(recording);
                });
            } catch (Exception ignored) {
            } finally {
                mHudPollPending.set(false);
            }
        });
    }

    /**
     * Single-daemon-thread coalescing status manifest writer. Callers snapshot
     * JSON immediately on enqueue; while a disk write is in flight, newer
     * snapshots overwrite the single pending slot so writes stay bounded,
     * thread-safe, and chronologically ordered without stalling the UI thread.
     */
    static final class StatusWriter {
        interface Sink {
            void write(String snapshotJson) throws Exception;
        }

        private final Sink mSink;
        private final Object mLock = new Object();
        private String mPendingJson;
        private boolean mStopped;
        private final Thread mThread;

        StatusWriter(Sink sink) {
            mSink = sink;
            mThread = new Thread(this::runLoop, "oos-status-writer");
            mThread.setDaemon(true);
            mThread.start();
        }

        void enqueue(JSONObject json) {
            if (json == null) {
                return;
            }
            enqueueSnapshot(json.toString());
        }

        void enqueueSnapshot(String snapshotJson) {
            if (snapshotJson == null) {
                return;
            }
            synchronized (mLock) {
                if (mStopped) {
                    return;
                }
                mPendingJson = snapshotJson;
                mLock.notifyAll();
            }
        }

        void shutdown() {
            synchronized (mLock) {
                mStopped = true;
                mPendingJson = null;
                mLock.notifyAll();
            }
        }

        boolean isAlive() {
            return mThread.isAlive();
        }

        private void runLoop() {
            while (true) {
                final String next;
                synchronized (mLock) {
                    while (mPendingJson == null && !mStopped) {
                        try {
                            mLock.wait();
                        } catch (InterruptedException ignored) {
                            if (mStopped) {
                                return;
                            }
                        }
                    }
                    if (mStopped) {
                        return;
                    }
                    next = mPendingJson;
                    mPendingJson = null;
                }
                try {
                    mSink.write(next);
                } catch (Throwable ignored) {
                }
            }
        }
    }

    private static boolean isSdlSurfaceReady() {
        if (SDLActivity.mSurface == null) {
            return false;
        }
        if (SDLActivity.mSurface.mIsSurfaceReady) {
            return true;
        }
        try {
            android.view.SurfaceHolder holder = SDLActivity.mSurface.getHolder();
            return holder != null
                    && holder.getSurface() != null
                    && holder.getSurface().isValid();
        } catch (RuntimeException ignored) {
            return false;
        }
    }

    private void startNativeIfNeeded() {
        SDLActivity.mHasFocus = true;
        SDLActivity.mIsResumedCalled = true;
        if (SDLActivity.mSurface == null || !isSdlSurfaceReady()) {
            Log.v(TAG, "deferring SDL thread start until surface ready");
            return;
        }
        resumeNativeThread();
        if (SDLActivity.mSDLThread != null) {
            return;
        }
        Log.v(TAG, "starting SDL thread (surface ready)");
        SDLActivity.mNextNativeState = SDLActivity.NativeState.RESUMED;
        SDLActivity.handleNativeState();
        if (SDLActivity.mSDLThread == null) {
            Log.w(TAG, "handleNativeState did not start SDLThread; forcing");
            Thread thread = new Thread(() -> {
                Log.v(TAG, "starting native SDL_main");
                SDLActivity.nativeRunMain(getMainSharedObject(), getMainFunction(), getArguments());
                Log.v(TAG, "native SDL_main finished");
            }, "SDLThread");
            SDLActivity.mSDLThread = thread;
            thread.start();
        }
    }

    private void requestPlaybackFocus() {
        setVolumeControlStream(AudioManager.STREAM_MUSIC);
        AudioManager audio = (AudioManager) getSystemService(AUDIO_SERVICE);
        if (audio != null) {
            audio.requestAudioFocus(null, AudioManager.STREAM_MUSIC, AudioManager.AUDIOFOCUS_GAIN);
        }
    }

    private void rememberRom(String path) {
        if (path == null || path.isEmpty()) {
            return;
        }
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putString(PREF_LAST_ROM, path).apply();
    }

    private void setKeepHud(boolean keep) {
        mKeepHud = keep;
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putBoolean(PREF_HUD, keep).apply();
        if (keep && !mUiVisible) {
            showHudBar();
        } else {
            hideHudBar();
        }
        refreshHud();
    }

    private void setFillScreen(boolean fill) {
        mFillScreen = fill;
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putBoolean(PREF_FIT, fill).apply();
        applyPresentMode();
    }

    private void setSmoothPlay(boolean enabled) {
        mSmoothPlay = enabled;
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putBoolean(PREF_PLAY, enabled).apply();
        applyPerformanceMode();
        refreshHud();
    }

    private void setPreferGpu(boolean enabled) {
        mPreferGpu = enabled;
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putBoolean(PREF_GPU, enabled).apply();
        applyPreferAccelerated();
        refreshHud();
    }

    private void setCaptureHotkeys(boolean enabled) {
        mCaptureHotkeys = enabled;
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putBoolean(PREF_HOTKEYS, enabled).apply();
        if (!enabled) {
            clearCaptureHotkeys();
        }
    }

    private void setR2CaptureMode(boolean enabled) {
        mR2CaptureMode = enabled;
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putBoolean(PREF_R2_CAPTURE, enabled).apply();
        clearCaptureHotkeys();
        clearFastForward();
    }

    private void setRecordInputHud(boolean enabled) {
        mRecordInputHud = enabled;
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putBoolean(PREF_REC_HUD, enabled).apply();
    }

    private void setReplayBufferEnabled(boolean enabled) {
        mReplayBufferEnabled = enabled;
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putBoolean(PREF_REPLAY_BUF, enabled).apply();
        if (mNativeReady && !mDestroyed && !mBgExecutor.isShutdown()) {
            mBgExecutor.execute(this::syncReplayBuffer);
        }
    }

    private void setTouchMenu(boolean enabled) {
        mTouchMenu = enabled;
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putBoolean(PREF_TOUCH_MENU, enabled).apply();
        mHandler.post(this::applyTouchMenuState);
    }

    private void setAutoRecovery(boolean enabled) {
        mAutoRecovery = enabled;
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putBoolean(PREF_AUTO_RECOVERY, enabled).apply();
        mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
    }

    private String appVersionName() {
        android.content.pm.PackageInfo info = packageInfo();
        return info == null || info.versionName == null ? "" : info.versionName;
    }

    private void installUncaughtCrashHandler() {
        if (sUncaughtHandlerInstalled) {
            return;
        }
        sUncaughtHandlerInstalled = true;
        final Thread.UncaughtExceptionHandler previous = Thread.getDefaultUncaughtExceptionHandler();
        Thread.setDefaultUncaughtExceptionHandler((thread, throwable) -> {
            try {
                MesenActivity cur = sInstance;
                if (cur != null) {
                    CrashRecovery.writeUncaughtCrashNote(
                            cur.capturesDir(),
                            throwable,
                            cur.currentRomPath(),
                            cur.mLastJumpLabel,
                            cur.appVersionName(),
                            System.currentTimeMillis());
                }
            } catch (Throwable ignored) {
            }
            if (previous != null) {
                previous.uncaughtException(thread, throwable);
            }
        });
    }

    private void ensureHealthyBeforeAction() {
        if (!mNativeReady || mDestroyed) {
            return;
        }
        if (!mCrashRecovery.isFlaggedCrashed() && !mCrashRecovery.isStalled()) {
            return;
        }
        Log.w(TAG, "Pre-action health reset (flagged=" + mCrashRecovery.isFlaggedCrashed()
                + " stalled=" + mCrashRecovery.isStalled() + ")");
        MesenNative.resetEmu();
        mCrashRecovery.clearCrashFlag();
        mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
        try {
            Thread.sleep(400L);
        } catch (InterruptedException ignored) {
            Thread.currentThread().interrupt();
        }
    }

    private void triggerAutoCrashRecovery(final CrashRecovery.Trigger trigger) {
        if (trigger == null || mDestroyed || !mNativeReady) {
            return;
        }
        if (!mRecoveryInProgress.compareAndSet(false, true)) {
            return;
        }
        Log.e(TAG, "SNES crash/hang detected (" + trigger.reason + "): " + trigger.detail);
        Thread recovery = new Thread(() -> {
            try {
                long wallNow = System.currentTimeMillis();
                File crashDir = CrashRecovery.createCrashFolder(capturesDir(), wallNow);
                try {
                    MesenNative.takeScreenshot(new File(crashDir, "crash.png").getAbsolutePath());
                } catch (Throwable ignored) {
                }
                try {
                    MesenNative.saveStateFile(new File(crashDir, "crash_state.mss").getAbsolutePath());
                } catch (Throwable ignored) {
                }
                String romPath = currentRomPath();
                String romBuild = romPath == null ? "" : RomLibrary.buildId(new File(romPath));
                CrashRecovery.ReportData report = new CrashRecovery.ReportData(
                        wallNow,
                        trigger.reason,
                        romPath == null ? "" : romPath,
                        currentRomSha256(),
                        romBuild,
                        mLastJumpLabel,
                        trigger.sample,
                        appVersionName());
                CrashRecovery.writeCrashReport(crashDir, report);
                mHandler.post(() -> {
                    if (!mDestroyed) {
                        clearFastForward();
                        clearCaptureHotkeys();
                    }
                });
                int beforeSnesFrame = MesenNative.readByte(Progression.SNES_FRAME);
                MesenNative.resetEmu();
                try {
                    Thread.sleep(350L);
                } catch (InterruptedException ignored) {
                    Thread.currentThread().interrupt();
                }
                int afterSnesFrame = MesenNative.readByte(Progression.SNES_FRAME);
                if (afterSnesFrame == beforeSnesFrame && romPath != null && new File(romPath).isFile()) {
                    bootRom(romPath, false);
                    try {
                        Thread.sleep(300L);
                    } catch (InterruptedException ignored) {
                        Thread.currentThread().interrupt();
                    }
                }
                mCrashRecovery.clearCrashFlag();
                mCrashRecovery.noteSafeTransition(SystemClock.elapsedRealtime());
                final String banner = "SNES crash recovered · report saved · console reset";
                mHandler.post(() -> {
                    if (!mDestroyed && mUi != null) {
                        mUi.openWarpsAfterCrashRecovery(banner);
                    }
                });
            } catch (Throwable t) {
                Log.e(TAG, "Auto crash recovery failed", t);
            } finally {
                mRecoveryInProgress.set(false);
            }
        }, "oos-crash-recovery");
        recovery.setDaemon(true);
        recovery.start();
    }

    private void syncReplayBuffer() {
        if (!mNativeReady || mDestroyed) {
            return;
        }
        synchronized (mCaptureLock) {
            if (isStudySessionActiveLocked()) {
                return;
            }
            if (mReplayBufferEnabled) {
                if (!MesenNative.isVideoRecording() && !MesenNative.isReplayBufferActive()) {
                    MesenNative.startReplayBuffer(20, mRecordInputHud);
                }
            } else if (MesenNative.isReplayBufferActive()) {
                MesenNative.stopReplayBuffer();
            }
        }
    }

    private String romDisplayName() {
        String path = currentRomPath();
        return (path != null && !path.isEmpty()) ? new File(path).getName() : "oracle";
    }

    private void updateRecBadgeUi(boolean recording) {
        StudySessionRecorder rec = mStudySession;
        if (rec != null && rec.isActive()) {
            if (mRecBadge != null) {
                if (mUiVisible) {
                    mRecBadge.setVisibility(View.GONE);
                } else {
                    StudySessionRecorder.SessionStatus st = rec.status();
                    mRecBadge.setText("\u25CF STUDY " + MediaCapture.formatDuration(st.elapsedSeconds)
                            + " \u00B7 S#" + st.segmentIndex);
                    mRecBadge.setVisibility(View.VISIBLE);
                    mRecBadge.bringToFront();
                }
            }
            return;
        }
        if (!recording) {
            mVideoStartElapsedMs = 0L;
            if (mRecBadge != null) {
                mRecBadge.setVisibility(View.GONE);
            }
            return;
        }
        if (mVideoStartElapsedMs <= 0L) {
            mVideoStartElapsedMs = SystemClock.elapsedRealtime();
        }
        if (mRecBadge != null) {
            if (mUiVisible) {
                mRecBadge.setVisibility(View.GONE);
            } else {
                long secs = Math.max(0L, (SystemClock.elapsedRealtime() - mVideoStartElapsedMs) / 1000L);
                mRecBadge.setText("\u25CF REC " + MediaCapture.formatDuration(secs));
                mRecBadge.setVisibility(View.VISIBLE);
                mRecBadge.bringToFront();
            }
        }
    }

    private String stopRecordingLocked(boolean publishGallery) {
        String activePath = MesenNative.videoRecordingPath();
        MesenNative.stopVideoRecording();
        mVideoStartElapsedMs = 0L;
        mHandler.post(() -> {
            if (!mDestroyed) {
                updateRecBadgeUi(false);
            }
        });
        if (activePath == null || activePath.isEmpty()) {
            return "Video recording stopped";
        }
        File out = new File(activePath);
        if (publishGallery && out.isFile() && out.length() > 0) {
            MediaGallery.publish(this, out, true);
        }
        if (publishGallery && mReplayBufferEnabled && !mDestroyed) {
            MesenNative.startReplayBuffer(20, mRecordInputHud);
        }
        return "Saved video: " + out.getName();
    }

    private void stopRecordingIfActive(boolean publishGallery) {
        if (!mNativeReady) {
            return;
        }
        synchronized (mCaptureLock) {
            if (MesenNative.isVideoRecording()) {
                stopRecordingLocked(publishGallery);
            }
            if (MesenNative.isReplayBufferActive()) {
                MesenNative.stopReplayBuffer();
            }
        }
    }

    private void clearMenuTriggerState() {
        mL2MenuKeyHeld = false;
        mL2MenuTriggerHeld = false;
        mL2MenuDown = false;
    }

    private void updateL2MenuHeld() {
        boolean next = mL2MenuKeyHeld || mL2MenuTriggerHeld;
        if (next == mL2MenuDown) {
            return;
        }
        mL2MenuDown = next;
        if (next && !mDestroyed) {
            if (mUiVisible) {
                if (mUi != null) {
                    mUi.onBack();
                }
            } else {
                openQuickMenu();
            }
        }
    }

    private void clearCaptureHotkeys() {
        mR2CaptureKeyHeld = false;
        mR2CaptureTriggerHeld = false;
        mR2CaptureHeld = false;
        mR2CaptureHoldFired = false;
        mHandler.removeCallbacks(mR2HoldRunnable);
    }

    private void updateR2CaptureHeld() {
        boolean next = !mUiVisible && mCaptureHotkeys && mR2CaptureMode
                && (mR2CaptureKeyHeld || mR2CaptureTriggerHeld);
        if (next == mR2CaptureHeld) {
            return;
        }
        mR2CaptureHeld = next;
        if (next) {
            mR2CaptureHoldFired = false;
            mHandler.removeCallbacks(mR2HoldRunnable);
            mHandler.postDelayed(mR2HoldRunnable, 550L);
        } else {
            mHandler.removeCallbacks(mR2HoldRunnable);
            boolean fireScreenshot = !mR2CaptureHoldFired && !mUiVisible
                    && mCaptureHotkeys && mR2CaptureMode && !mDestroyed;
            mR2CaptureHoldFired = false;
            if (fireScreenshot) {
                triggerScreenshotFromHotkey();
            }
        }
    }

    private void triggerScreenshotFromHotkey() {
        if (!mNativeReady || mDestroyed || mBgExecutor.isShutdown()) {
            return;
        }
        mBgExecutor.execute(() -> {
            if (mDestroyed) {
                return;
            }
            String msg = takeScreenshot();
            mHandler.post(() -> {
                if (!mDestroyed) {
                    Toast.makeText(this, msg, Toast.LENGTH_SHORT).show();
                }
            });
        });
    }

    private void triggerToggleVideoFromHotkey() {
        if (!mNativeReady || mDestroyed || mBgExecutor.isShutdown()) {
            return;
        }
        mBgExecutor.execute(() -> {
            if (mDestroyed) {
                return;
            }
            String msg = toggleVideoRecording();
            mHandler.post(() -> {
                if (!mDestroyed) {
                    refreshHud();
                    Toast.makeText(this, msg, Toast.LENGTH_SHORT).show();
                }
            });
        });
    }

    private void dispatchPendingCaptureActions() {
        if (!mNativeReady || mDestroyed || mBgExecutor.isShutdown()) {
            return;
        }
        final boolean startVideo = mPendingStartVideo;
        final boolean screenshot = mPendingScreenshot;
        final boolean dumpReplay = mPendingDumpReplay;
        final Boolean replayBuf = mPendingReplayBuffer;
        final Integer overlayMask = mPendingOverlayMask;
        final String bugCat = mPendingBugSnapshotCategory;
        final String studyCmd = mPendingStudyCmd;
        final String studyTag = mPendingStudyTag;
        final String studyNote = mPendingStudyNote;
        mPendingStartVideo = false;
        mPendingScreenshot = false;
        mPendingDumpReplay = false;
        mPendingReplayBuffer = null;
        mPendingOverlayMask = null;
        mPendingBugSnapshotCategory = null;
        mPendingStudyCmd = null;
        mPendingStudyTag = null;
        mPendingStudyNote = null;
        if (!startVideo && !screenshot && !dumpReplay && replayBuf == null
                && overlayMask == null && bugCat == null && studyCmd == null) {
            return;
        }
        mBgExecutor.execute(() -> {
            if (mDestroyed) {
                return;
            }
            if (overlayMask != null) {
                mOverlayMask = overlayMask & 0x07;
                MesenNative.setDebugOverlayMask(mOverlayMask);
            }
            if (replayBuf != null) {
                mReplayBufferEnabled = replayBuf;
                getSharedPreferences(PREFS, MODE_PRIVATE).edit().putBoolean(PREF_REPLAY_BUF, replayBuf).apply();
                syncReplayBuffer();
            }
            if (startVideo && !MesenNative.isVideoRecording()) {
                toast(toggleVideoRecording());
            }
            if (screenshot) {
                toast(takeScreenshot());
            }
            if (dumpReplay) {
                toast(dumpReplayClip());
            }
            if (bugCat != null) {
                toast(captureBugSnapshot(bugCat));
            }
            if (studyCmd != null) {
                if ("start".equals(studyCmd)) {
                    if (!isStudySessionActive()) {
                        toast(toggleStudySession());
                    }
                } else if ("stop".equals(studyCmd)) {
                    if (isStudySessionActive()) {
                        toast(toggleStudySession());
                    }
                } else if ("mark".equals(studyCmd) || "mark_moment".equals(studyCmd) || "mark_bug".equals(studyCmd)) {
                    final String tag = "mark_bug".equals(studyCmd)
                            ? "bug"
                            : ((studyTag != null && !studyTag.trim().isEmpty()) ? studyTag.trim() : "moment");
                    final String note = studyNote != null ? studyNote : "";
                    synchronized (mCaptureLock) {
                        if (!isStudySessionActiveLocked()) {
                            toast("Start Study Session first (menu-only)");
                        } else {
                            toast(mStudySession.addBookmark(tag, note));
                        }
                    }
                }
            }
        });
    }

    private void setFastForwardKeyHeld(boolean enabled) {
        mFastForwardKeyHeld = enabled;
        updateFastForward();
    }

    private void setFastForwardTriggerHeld(boolean enabled) {
        mFastForwardTriggerHeld = enabled;
        updateFastForward();
    }

    private void clearFastForward() {
        mFastForwardKeyHeld = false;
        mFastForwardTriggerHeld = false;
        updateFastForward();
    }

    private void updateFastForward() {
        setFastForwardHeld(!mUiVisible
                && (mFastForwardKeyHeld || mFastForwardTriggerHeld || mStickyFast));
    }

    private void setFastForwardHeld(boolean enabled) {
        if (mFastForwardHeld == enabled) {
            return;
        }
        mFastForwardHeld = enabled;
        if (mNativeReady) {
            MesenNative.setFastForward(enabled);
        }
        if (enabled && !mUiVisible) {
            showHudBar();
        } else if (!mUiVisible) {
            mHandler.postDelayed(this::hideHudBar, 800);
        }
        refreshHud();
    }

    private void applyIntentPrefs(Intent intent) {
        if (intent == null) {
            return;
        }
        if (intent.hasExtra("note")) {
            showPlaytestNote(intent.getStringExtra("note"), intent.getIntExtra("note_secs", 20));
        }
        if (intent.hasExtra("keep_hud")) {
            setKeepHud(intent.getBooleanExtra("keep_hud", false));
        }
        if (intent.hasExtra("fill_screen")) {
            setFillScreen(intent.getBooleanExtra("fill_screen", false));
        }
        if (intent.hasExtra("smooth_play")) {
            setSmoothPlay(intent.getBooleanExtra("smooth_play", true));
        }
        if (intent.hasExtra("gpu_blit")) {
            setPreferGpu(intent.getBooleanExtra("gpu_blit", true));
        }
        if (intent.hasExtra("fast_forward")) {
            setStickyFastForward(intent.getBooleanExtra("fast_forward", false));
        }
        if (intent.hasExtra("turbo_speed")) {
            setTurboSpeedPercent(intent.getIntExtra("turbo_speed", FrameRateTracker.DEFAULT_TURBO_SPEED));
        }
        if (intent.hasExtra("r2_capture")) {
            setR2CaptureMode(intent.getBooleanExtra("r2_capture", false));
        }
        if (intent.hasExtra("record_video")) {
            boolean wantRec = intent.getBooleanExtra("record_video", false);
            if (wantRec) {
                mPendingStartVideo = true;
            } else {
                mPendingStartVideo = false;
                if (mNativeReady && !mDestroyed && !mBgExecutor.isShutdown()) {
                    mBgExecutor.execute(() -> {
                        if (mNativeReady && !mDestroyed) {
                            synchronized (mCaptureLock) {
                                if (MesenNative.isVideoRecording()) {
                                    toast(stopRecordingLocked(true));
                                }
                            }
                        }
                    });
                }
            }
        }
        if (intent.getBooleanExtra("screenshot", false)) {
            mPendingScreenshot = true;
        }
        if (intent.hasExtra("replay_buffer")) {
            mPendingReplayBuffer = intent.getBooleanExtra("replay_buffer", false);
        }
        if (intent.getBooleanExtra("dump_replay", false)) {
            mPendingDumpReplay = true;
        }
        if (intent.hasExtra("overlay_mask")) {
            mPendingOverlayMask = intent.getIntExtra("overlay_mask", 0);
        }
        if (intent.hasExtra("bug_snapshot")) {
            String cat = intent.getStringExtra("bug_snapshot");
            mPendingBugSnapshotCategory = (cat == null || cat.trim().isEmpty())
                    ? MediaCapture.BUG_CATEGORIES[0]
                    : cat;
        }
        if (intent.hasExtra("study_cmd")) {
            String cmd = intent.getStringExtra("study_cmd");
            if (cmd != null && !cmd.trim().isEmpty()) {
                mPendingStudyCmd = cmd.trim().toLowerCase(Locale.US);
                mPendingStudyTag = intent.getStringExtra("study_tag");
                mPendingStudyNote = intent.getStringExtra("study_note");
            }
        }
        if (mNativeReady && (mPendingStartVideo || mPendingScreenshot || mPendingDumpReplay
                || mPendingReplayBuffer != null || mPendingOverlayMask != null
                || mPendingBugSnapshotCategory != null || mPendingStudyCmd != null)) {
            dispatchPendingCaptureActions();
        }
    }

    private void showPlaytestNote(String text, int seconds) {
        if (mLayout == null) {
            return;
        }
        mHandler.removeCallbacks(mHideNote);
        if (text == null || text.trim().isEmpty()) {
            mHideNote.run();
            return;
        }
        if (mNoteView == null) {
            float dp = getResources().getDisplayMetrics().density;
            mNoteView = new TextView(this);
            mNoteView.setTextColor(TEXT_PRIMARY);
            mNoteView.setTextSize(17);
            mNoteView.setBackgroundColor(Color.parseColor("#E6141A22"));
            int pad = Math.round(10 * dp);
            mNoteView.setPadding(pad, pad, pad, pad);
            mNoteView.setGravity(Gravity.CENTER);
            mNoteView.setFocusable(false);
            RelativeLayout.LayoutParams lp = new RelativeLayout.LayoutParams(
                    ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
            lp.addRule(RelativeLayout.ALIGN_PARENT_BOTTOM);
            int margin = Math.round(8 * dp);
            lp.setMargins(margin, margin, margin, margin);
            mLayout.addView(mNoteView, lp);
        }
        mNoteView.setText(text);
        mNoteView.setVisibility(View.VISIBLE);
        mNoteView.bringToFront();
        Log.i(TAG, "playtest note: " + text);
        if (seconds > 0) {
            mHandler.postDelayed(mHideNote, seconds * 1000L);
        }
    }

    private void applyPresentMode() {
        if (mNativeReady) {
            MesenNative.setPresentMode(mFillScreen ? 1 : 0);
        }
    }

    private void applyTurboSpeed() {
        if (mNativeReady) {
            MesenNative.setTurboSpeed(mTurboSpeed);
        }
    }

    private void applyPerformanceMode() {
        if (mNativeReady) {
            MesenNative.setPerformanceMode(mSmoothPlay);
        }
    }

    private void applyPreferAccelerated() {
        if (mNativeReady) {
            MesenNative.setPreferAccelerated(mPreferGpu);
        }
    }

    /** Copies Name.srm beside the ROM into Saves/; when forceSrm is true, backs up and overwrites. */
    private BatterySaveSeed.Status seedBatterySave(String romPath, boolean forceSrm) {
        File rom = new File(romPath);
        File saves = savesDir();
        BatterySaveSeed.Status status = forceSrm
                ? BatterySaveSeed.forceSeed(rom, saves)
                : BatterySaveSeed.seed(rom, saves);
        Log.v(TAG, "battery save " + (forceSrm ? "forceSeed " : "seed ") + status + " for " + romPath);
        return status;
    }

    private static boolean isSameSaveTarget(String previousRom, String nextRom) {
        if (previousRom == null || previousRom.isEmpty() || nextRom == null || nextRom.isEmpty()) {
            return false;
        }
        return BatterySaveSeed.baseName(new File(previousRom))
                .equals(BatterySaveSeed.baseName(new File(nextRom)));
    }

    private static void syncLiveSramFromFile(File srmFile) {
        if (srmFile == null || !srmFile.isFile() || srmFile.length() <= 0
                || srmFile.length() > BatterySaveSeed.MAX_SRM_BYTES) {
            return;
        }
        try (java.io.FileInputStream in = new java.io.FileInputStream(srmFile)) {
            byte[] buf = new byte[8192];
            int offset = 0;
            int n;
            while ((n = in.read(buf)) > 0) {
                for (int i = 0; i < n; i++) {
                    if (!MesenNative.writeSram(offset, buf[i] & 0xFF)) {
                        return;
                    }
                    offset++;
                }
            }
        } catch (IOException e) {
            Log.w(TAG, "syncLiveSramFromFile failed", e);
        }
    }

    private static String romSource(File rom) {
        String path = rom.getAbsolutePath();
        if (path.contains("/snes/")) {
            return "snes";
        }
        if (path.contains("OracleOfSecrets")) {
            return "drop";
        }
        if (path.contains("ca.mesen.oos")) {
            return "app";
        }
        return "";
    }

    private static String modeLabel(JSONObject json) {
        int mode = json.optInt("mode", -1);
        int sub = json.optInt("sub", -1);
        int indoor = json.optInt("indoor", 0);
        int area = json.optInt("area", 0);
        int room = json.optInt("room", 0);
        String name;
        switch (mode) {
            case 0x00: name = "TITLE"; break;
            case 0x01: name = "FILE"; break;
            case 0x02: name = "DUNGEON"; break;
            case 0x09: name = "FIELD"; break;
            case 0x0E: name = "TEXT"; break;
            case 0x14: name = "INTRO"; break;
            default: name = mode < 0 ? "—" : String.format("$%02X", mode);
        }
        if (mode == 0x02) {
            return String.format("%s $%02X", name, room & 0xFF);
        }
        if (mode == 0x09) {
            return String.format("%s $%02X", name, area & 0xFF);
        }
        if (indoor != 0 && indoor != -1 && mode > 0) {
            return String.format("%s in $%02X", name, room & 0xFF);
        }
        if (sub >= 0) {
            return String.format("%s.%02X", name, sub & 0xFF);
        }
        return name;
    }

    private static String performanceLabel(boolean paused, Double observedFps) {
        if (paused) {
            return observedFps == null
                    ? "PAUSED"
                    : String.format(Locale.US, "PAUSED · last %.1f fps", observedFps);
        }
        return observedFps == null
                ? "measuring"
                : String.format(Locale.US, "%.1f fps", observedFps);
    }

    private void setSurfaceFocusable(boolean focusable) {
        if (mSurface == null) {
            return;
        }
        mSurface.setFocusable(focusable);
        mSurface.setFocusableInTouchMode(focusable);
        if (focusable) {
            mSurface.requestFocus();
        } else if (mSurface.isFocused()) {
            mSurface.clearFocus();
        }
    }

    private static void forwardPadToSdl(KeyEvent event) {
        int deviceId = event.getDeviceId();
        if (!SDLControllerManager.isDeviceSDLJoystick(deviceId)) {
            return;
        }
        int keyCode = event.getKeyCode();
        if (event.getAction() == KeyEvent.ACTION_DOWN) {
            SDLControllerManager.onNativePadDown(deviceId, keyCode);
        } else if (event.getAction() == KeyEvent.ACTION_UP) {
            SDLControllerManager.onNativePadUp(deviceId, keyCode);
        }
    }
}
