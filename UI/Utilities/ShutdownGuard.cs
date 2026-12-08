using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Mesen.Utilities
{
	/// <summary>
	/// Keeps process termination on the graceful shutdown path and bounds how long
	/// that path may take.
	///
	/// Without signal handlers, .NET's default SIGTERM/SIGINT/SIGHUP handling calls
	/// exit() on a runtime thread while the UI, Avalonia's compositor and the
	/// emulation threads are still running.  The native atexit release then tears
	/// down the core underneath live threads (observed SIGSEGV in
	/// AvnGlRenderingSession/PostDispatcherCallback), the socket file is left
	/// behind, and settings are not saved.
	/// </summary>
	internal static class ShutdownGuard
	{
		private static readonly TimeSpan WatchdogTimeout = TimeSpan.FromSeconds(20);

		private static readonly List<PosixSignalRegistration> _registrations = new();
		private static Action<PosixSignal>? _requestShutdown;
		private static int _signalCount;
		private static int _watchdogArmed;

		[DllImport("libc", EntryPoint = "_exit")]
		private static extern void SysExit(int status);

		public static bool TraceEnabled
		{
			get
			{
				string? value = Environment.GetEnvironmentVariable("MESEN2_SHUTDOWN_TRACE");
				return !string.IsNullOrWhiteSpace(value) && value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase);
			}
		}

		public static void Trace(string message)
		{
			if(TraceEnabled) {
				try {
					Console.Error.WriteLine("[Shutdown] " + message);
				} catch {
					// Tracing must never affect shutdown.
				}
			}
		}

		/// <summary>
		/// Routes SIGTERM, SIGINT and SIGHUP to <paramref name="requestShutdown"/>
		/// (invoked on the signal thread; it must only post work).  A second
		/// signal, or a shutdown that outlives the watchdog, exits immediately.
		/// </summary>
		public static void RegisterSignalHandlers(Action<PosixSignal> requestShutdown)
		{
			if(OperatingSystem.IsWindows() || _registrations.Count > 0) {
				return;
			}

			_requestShutdown = requestShutdown;
			foreach(PosixSignal signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP }) {
				try {
					_registrations.Add(PosixSignalRegistration.Create(signal, OnSignal));
				} catch(Exception ex) {
					Trace("Could not register " + signal + ": " + ex.Message);
				}
			}
		}

		private static void OnSignal(PosixSignalContext context)
		{
			context.Cancel = true;
			int exitCode = 128 + context.Signal switch {
				PosixSignal.SIGHUP => 1,
				PosixSignal.SIGINT => 2,
				_ => 15
			};

			if(Interlocked.Increment(ref _signalCount) > 1) {
				Trace("Second termination signal (" + context.Signal + "); exiting immediately");
				HardExit(exitCode);
				return;
			}

			Trace("Received " + context.Signal + "; starting graceful shutdown");
			ArmWatchdog(exitCode);
			try {
				_requestShutdown?.Invoke(context.Signal);
			} catch(Exception ex) {
				Trace("Graceful shutdown request failed: " + ex);
				HardExit(exitCode);
			}
		}

		/// <summary>
		/// Starts a one-shot timer that terminates the process if graceful shutdown
		/// has not finished in time.  It skips atexit handlers and static
		/// destructors on purpose: those are what crash or deadlock when native
		/// teardown is stuck.  Settings are saved before native teardown begins.
		/// </summary>
		public static void ArmWatchdog(int exitCode = 1)
		{
			if(Interlocked.Exchange(ref _watchdogArmed, 1) != 0) {
				return;
			}

			Thread watchdog = new Thread(() => {
				Thread.Sleep(WatchdogTimeout);
				Trace("Shutdown did not finish within " + WatchdogTimeout.TotalSeconds + "s; exiting immediately");
				HardExit(exitCode);
			}) {
				IsBackground = true,
				Name = "Mesen shutdown watchdog"
			};
			watchdog.Start();
		}

		private static void HardExit(int exitCode)
		{
			try {
				Console.Error.Flush();
			} catch {
			}

			if(OperatingSystem.IsWindows()) {
				Environment.FailFast("Mesen shutdown watchdog");
			} else {
				SysExit(exitCode);
			}
		}
	}
}
