#pragma once
#include "pch.h"
#include "Utilities/SimpleLock.h"
#include "Shared/MemoryType.h"
#include "Shared/CpuType.h"
#include <thread>
#include <atomic>
#include <functional>
#include <unordered_map>
#include <deque>
#include <set>
#include <chrono>

class Emulator;

// Error codes for better error categorization
enum class SocketErrorCode {
	None = 0,
	InvalidRequest = 1,
	MissingParameter = 2,
	InvalidParameter = 3,
	CommandNotFound = 4,
	NotImplemented = 5,
	EmulatorNotRunning = 6,
	DebuggerNotAvailable = 7,
	MemoryOutOfRange = 8,
	RequestTooLarge = 9,
	Timeout = 10,
	ConnectionError = 11,
	InternalError = 12,
	PermissionDenied = 13,
	ResourceExhausted = 14,
	InvalidState = 15
};

// Log level for filtering debug messages
enum class SocketLogLevel {
	Debug = 0,
	Info = 1,
	Warn = 2,
	Error = 3
};

// JSON-like command structure (simple key-value parsing)
struct SocketCommand {
	string type;
	unordered_map<string, string> params;
	int clientFd = -1;

	// Validation helpers
	bool HasParam(const string& key) const {
		return params.find(key) != params.end();
	}

	string GetParam(const string& key, const string& defaultValue = "") const {
		auto it = params.find(key);
		return (it != params.end()) ? it->second : defaultValue;
	}
};

struct SocketResponse {
	bool success;
	string data;
	string error;
	SocketErrorCode errorCode = SocketErrorCode::None;
	bool retryable = false;  // Hint for client retry

	string ToJson() const;
};

// Command handler type
using CommandHandler = std::function<SocketResponse(Emulator*, const SocketCommand&)>;

// Memory snapshot for diff operations
struct MemorySnapshot {
	string name;
	vector<uint8_t> data;
	uint32_t memoryType;
	uint64_t timestamp;
};

// P register change tracking for debugging processor status
struct PRegisterChange {
	uint32_t pc;           // Full 24-bit address (K:PC)
	uint8_t oldP;          // P before instruction
	uint8_t newP;          // P after instruction
	uint8_t opcode;        // Instruction that caused change
	uint64_t cycleCount;   // For timeline correlation
};

// Memory write attribution for debugging memory corruption
struct MemoryWriteRecord {
	uint32_t pc;           // PC that executed the write
	uint32_t addr;         // Address written to
	uint16_t value;        // Value written (8 or 16 bit)
	uint8_t size;          // 1 or 2 bytes
	uint8_t opcode;        // Opcode that performed the write (STA, STX, STY, PHA, etc.)
	uint64_t cycleCount;   // Timing
	uint16_t stackPointer; // SP at time of write (for call stack depth)
};

// Memory watch region for tracking writes
struct MemoryWatchRegion {
	uint32_t id;
	uint32_t startAddr;
	uint32_t endAddr;
	uint32_t maxDepth;
	string condition;  // Optional expression; when non-empty, log only when expression evaluates to non-zero
};

// Watch trigger for conditional breakpoints/events
struct WatchTrigger {
	uint32_t id;
	uint32_t addr;
	uint16_t value;       // Value to match
	string condition;     // "eq", "ne", "lt", "gt", "lte", "gte"
	bool enabled;
	bool triggered;       // Set true when condition met
};

// Symbol table entry for Oracle debugging
struct SymbolEntry {
	string name;
	uint32_t addr;
	uint8_t size;          // 1, 2, or 3 bytes
	string type;           // "byte", "word", "long"
};

// Breakpoint info for socket API
struct SocketBreakpoint {
	uint32_t id;
	CpuType cpuType;
	MemoryType memoryType;
	uint8_t type;  // BreakpointTypeFlags
	int32_t startAddr;
	int32_t endAddr;
	bool enabled;
	string condition;
};

// Logpoint: breakpoint that logs without halting
struct SocketLogpoint {
	uint32_t id;
	CpuType cpuType;
	int32_t addr;
	bool enabled;
	string expression;  // Expression to evaluate and log
};

// Logpoint hit record
struct LogpointHit {
	uint32_t logpointId;
	uint32_t pc;
	CpuType cpuType;
	uint64_t cycleCount;
	string value;  // Evaluated expression result
};

// Request validation structure
struct CommandValidation {
	size_t maxRequestSize;  // Max request size in bytes
	size_t maxParams;       // Max number of parameters
	std::set<string> requiredParams;  // Required parameter keys
	std::set<string> optionalParams;  // Optional parameter keys
	bool allowEmptyParams;  // Allow commands with no params
};

// Agent registration info
struct AgentInfo {
	string agentId;
	string agentName;
	string version;
	uint64_t connectedAt;
	uint64_t lastSeen;
	int clientFd;
};

// Command history entry
struct CommandHistoryEntry {
	string command;
	string timestamp;
	SocketErrorCode errorCode;
	uint64_t latencyUs;  // Latency in microseconds
	uint64_t seq = 0;        // Monotonic per process; lets observers poll with since=<seq>
	uint64_t frame = 0;      // Emulator frame count after the command (0 when no ROM)
	uint64_t timeMs = 0;     // Unix epoch milliseconds
	bool success = false;
	string paramsJson;       // Truncated JSON object of request params
};

struct SaveLoadResult {
	bool valid = false;
	bool success = false;
	string path;
	string error;
	uint64_t frame = 0;
	uint64_t timestampMs = 0;
};

// "New ROM available" offer shown to the player, plus the result of the last live load.
struct RomOfferState {
	bool pending = false;
	bool snoozed = false;
	bool loading = false;
	uint32_t id = 0;
	string path;
	string label;
	string notes;
	uint64_t offeredAtMs = 0;

	uint32_t loadCount = 0;
	bool lastOk = false;
	string lastPath;
	string lastLabel;
	string lastError;
	string lastStatePath;
	string lastSavePath;
	string lastBackupPath;
	int lastResumeFile = 0;
	uint64_t lastAtMs = 0;
};

class SocketServer {
private:
	Emulator* _emu;
	unique_ptr<thread> _serverThread;
	atomic<bool> _running;
	int _serverFd = -1;
	string _socketPath;
	bool _useTcp = false;
	uint16_t _tcpPort = 0;
	string _tcpBind;
	SimpleLock _lock;
	string _videoRecordOwner;
	string _videoRecordPath;
	uint32_t _videoRecordStartFrame = 0;

	unordered_map<string, CommandHandler> _handlers;

	// Memory snapshots for diff operations (static for use in static handlers)
	static unordered_map<string, MemorySnapshot> _snapshots;
	static SimpleLock _snapshotLock;

	// Breakpoint management (static for use in static handlers)
	static vector<SocketBreakpoint> _breakpoints;
	static uint32_t _nextBreakpointId;
	static SimpleLock _breakpointLock;

	// P register change tracking (static for use in static handlers)
	static std::deque<PRegisterChange> _pRegisterLog;
	static uint32_t _pRegisterLogMaxSize;
	static atomic<bool> _pRegisterWatchEnabled;
	static uint8_t _lastPRegister;
	static SimpleLock _pRegisterLock;

	// Memory write attribution (static for use in static handlers)
	static vector<MemoryWatchRegion> _memoryWatches;
	static unordered_map<uint32_t, std::deque<MemoryWriteRecord>> _memoryWriteLog;
	static uint32_t _nextMemoryWatchId;
	static atomic<bool> _hasMemoryWatches;
	static SimpleLock _memoryWatchLock;

	// Symbol table (static for use in static handlers)
	static unordered_map<string, SymbolEntry> _symbolTable;
	static SimpleLock _symbolLock;
	static string _lastSymbolFilePath;  // For SYMBOLS_RELOAD when no path given

	// Logpoints (static for use in static handlers)
	static vector<SocketLogpoint> _logpoints;
	static std::deque<LogpointHit> _logpointHits;
	static uint32_t _nextLogpointId;
	static uint32_t _logpointHitMaxSize;
	static atomic<bool> _hasLogpoints;
	static SimpleLock _logpointLock;

	// Event subscription (static for use in static handlers)
	// Maps client FD -> set of subscribed event types
	static unordered_map<int, std::set<string>> _eventSubscriptions;
	static SimpleLock _eventLock;

	// Agent registration (static for use in static handlers)
	static unordered_map<int, AgentInfo> _registeredAgents;
	static SimpleLock _agentLock;

	// Command history for debugging (static for use in static handlers)
	static std::deque<CommandHistoryEntry> _commandHistory;
	static uint32_t _commandHistoryMaxSize;
	static uint64_t _commandHistorySeq;
	static string SummarizeParams(const SocketCommand& cmd);
	static SimpleLock _historyLock;

	// Save/load serialization guards and status
	static SimpleLock _saveLoadLock;
	static SimpleLock _saveLoadStatusLock;
	static SaveLoadResult _lastSaveResult;
	static SaveLoadResult _lastLoadResult;

	// Request validation rules per command type
	static unordered_map<string, CommandValidation> _validationRules;
	static SimpleLock _validationLock;

	// Log level control
	static SocketLogLevel _logLevel;
	static SimpleLock _logLevelLock;

	// State diff caching
	static unordered_map<string, string> _lastState;
	static SimpleLock _stateLock;

	// Watch triggers
	static vector<WatchTrigger> _watchTriggers;
	static uint32_t _nextWatchTriggerId;
	static SimpleLock _watchTriggerLock;

	// Helper to sync breakpoints with emulator
	static void SyncBreakpoints(Emulator* emu);

	// Request validation helper
	static bool ValidateCommand(const SocketCommand& cmd, string& error, SocketErrorCode& errorCode);

	// Initialize validation rules (called once)
	static void InitializeValidationRules();

	// Debugger auto-detach guard: socket reads attach the debugger, which slows
	// emulation (RG353P: 60 -> ~18 fps). When the socket attached it and no client
	// has been connected for kAutoDetachIdle with no socket breakpoints/watches/
	// logpoints/traces left, detach it again.
	bool _socketStartedDebugger = false;
	std::chrono::steady_clock::time_point _lastClientActivity = std::chrono::steady_clock::now();
	bool HasActiveSocketDebugState();
	void MaybeAutoDetachDebugger(size_t clientCount);

	void ServerLoop();
	bool HandleClient(int clientFd);
	static void CloseClient(int clientFd);
	static bool WriteClientResponse(int clientFd, const string& data);
	bool ParseCommand(const string& json, SocketCommand& cmd, string& error);
	void RegisterHandlers();

	// Built-in command handlers
	static SocketResponse HandlePing(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleState(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleHealth(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandlePause(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleResume(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleStopDebugger(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleReset(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleLoadRom(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleRead(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleRead16(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleWrite(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleWrite16(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleReadBlock(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleWriteBlock(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleSaveState(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleSaveStateLabel(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleLoadState(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleLoadScript(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleExecLua(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleScreenshot(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleAviRecord(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleAviStop(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleAviStatus(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleOverlay(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleGetCpuState(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleStateInspector(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleSetInput(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleDisasm(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleStep(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleRunFrame(Emulator* emu, const SocketCommand& cmd);
        static SocketResponse HandleCallstack(Emulator* emu, const SocketCommand& cmd);
        static SocketResponse HandleOsd(Emulator* emu, const SocketCommand& cmd);

	// Emulation control handlers
	static SocketResponse HandleRomInfo(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleRewind(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleCheat(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleSpeed(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleEval(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleMemorySize(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleSetPc(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleDrawPath(Emulator* emu, const SocketCommand& cmd);

	// Memory analysis handlers
	static SocketResponse HandleSearch(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleSnapshot(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleDiff(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleLabels(Emulator* emu, const SocketCommand& cmd);

	// Breakpoint handlers
	static SocketResponse HandleBreakpoint(Emulator* emu, const SocketCommand& cmd);

	// Batch handler
	static SocketResponse HandleBatch(Emulator* emu, const SocketCommand& cmd);

	// Trace handler
	static SocketResponse HandleTrace(Emulator* emu, const SocketCommand& cmd);

	// Logpoint handler
	static SocketResponse HandleLogpoint(Emulator* emu, const SocketCommand& cmd);

	// Subscribe handler
	static SocketResponse HandleSubscribe(Emulator* emu, const SocketCommand& cmd);

	// P register tracking handlers
	static SocketResponse HandlePWatch(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandlePLog(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandlePAssert(Emulator* emu, const SocketCommand& cmd);

	// Memory write attribution handlers
	static SocketResponse HandleMemWatchWrites(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleMemBlame(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleStackRetaddr(Emulator* emu, const SocketCommand& cmd);

	// Symbol table handlers
	static SocketResponse HandleSymbolsLoad(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleSymbolsReload(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleSymbolsResolve(Emulator* emu, const SocketCommand& cmd);

	// Collision overlay handlers
	static SocketResponse HandleCollisionOverlay(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleCollisionDump(Emulator* emu, const SocketCommand& cmd);

	// Performance handlers
	static SocketResponse HandleReadBlockBinary(Emulator* emu, const SocketCommand& cmd);

	// API discovery handlers
	static SocketResponse HandleHelp(Emulator* emu, const SocketCommand& cmd);

	// ALTTP game state handlers
	static SocketResponse HandleGameState(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleSprites(Emulator* emu, const SocketCommand& cmd);

	// Agent discovery & health handlers
	static SocketResponse HandleVideoRecord(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleCapabilities(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleAgentRegister(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleMetrics(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleLogLevel(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleCommandHistory(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleDebugLog(Emulator* emu, const SocketCommand& cmd);

	// YAZE state sync handlers
	static SocketResponse HandleSaveStateSync(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleSaveStateWatch(Emulator* emu, const SocketCommand& cmd);

	// Agent-friendly feature handlers
	static SocketResponse HandleStateDiff(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleWatchTrigger(Emulator* emu, const SocketCommand& cmd);

	// Capture handlers (SocketServerCapture.cpp)
	static SocketResponse HandleCamera(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleRecord(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleMovie(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleLive(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleProject(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleCaptureScreenshot(Emulator* emu, const SocketCommand& cmd);
	// ROM offer / live load (hand a new build to a running session)
	static RomOfferState _romOffer;
	static SimpleLock _romOfferLock;
	static atomic<bool> _romLiveLoadBusy;
	static SocketResponse HandleOfferRom(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleOfferRomStatus(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleOfferRomClear(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleLoadRomLive(Emulator* emu, const SocketCommand& cmd);
	static SocketResponse HandleEmuLog(Emulator* emu, const SocketCommand& cmd);
	static bool LoadRomLive(Emulator* emu, const string& romPath, const string& label, bool saveState, bool resume, string& error);
	static atomic<int> _resumeFile;
	static uint32_t _resumeStartFrame;
	static uint32_t _resumeNextPressFrame;
	static bool _resumeSeenTitle;
	static void NotifyRomOfferChanged(Emulator* emu);

public:
	static bool ParseMemoryTypeName(const string& name, MemoryType& type);

	SocketServer(Emulator* emu);
	~SocketServer();

	void Start();
	void Stop();
	bool IsRunning() const { return _running; }
	string GetSocketPath() const { return _socketPath; }
	bool IsTcp() const { return _useTcp; }
	uint16_t GetTcpPort() const { return _tcpPort; }

	// Status file management
	void UpdateStatusFile();
	string GetStatusFilePath() const;

	// Register custom command handler
	void RegisterHandler(const string& command, CommandHandler handler);

	// Debugger hook methods - called from SnesDebugger to log events
	static void LogPRegisterChange(uint32_t pc, uint8_t oldP, uint8_t newP, uint8_t opcode, uint64_t cycleCount);
	static void LogMemoryWrite(uint32_t pc, uint32_t addr, uint16_t value, uint8_t size, uint64_t cycleCount, uint16_t stackPointer, uint8_t opcode = 0, Emulator* emu = nullptr);
	static void CheckLogpoints(CpuType cpuType, uint32_t pc, Emulator* emu);
	static void BroadcastEvent(string eventType, string data);
	static bool HasEventSubscribers();
	static bool IsPRegisterWatchEnabled() { return _pRegisterWatchEnabled.load(std::memory_order_relaxed); }
	static bool HasMemoryWatch(uint32_t addr);
	static bool HasLogpoints() { return _hasLogpoints.load(std::memory_order_relaxed); }

	// ROM offer accessors - called from the UI banner through the interop layer
	static string GetRomOfferJson();
	static bool AcceptRomOffer(Emulator* emu, string& error);
	static void SnoozeRomOffer(Emulator* emu);
	static void ProcessRomResume(Emulator* emu);

	// Collision overlay accessors - called from WatchHud for rendering
	static bool IsCollisionOverlayEnabled();
	static string GetCollisionOverlayMode();
	static const vector<uint8_t>& GetCollisionHighlightTiles();
};
