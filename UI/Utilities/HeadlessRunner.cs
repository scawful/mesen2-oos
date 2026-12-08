using Mesen.Config;
using Mesen.Config.Shortcuts;
using Mesen.Debugger.Utilities;
using Mesen.Interop;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Mesen.Utilities
{
	internal static class HeadlessRunner
	{
		internal static int Run(string[] args)
		{
			CommandLineHelper cmdLine = new(args, true);

			EmuApi.InitDll();
			ConfigManager.LoadConfig();

			EmuApi.InitializeEmu(
				ConfigManager.HomeFolder,
				IntPtr.Zero,
				IntPtr.Zero,
				true,
				cmdLine.NoAudio,
				true,
				cmdLine.NoInput
			);

			ConfigManager.Config.RemoveObsoleteConfig();
			ConfigManager.Config.InitializeDefaults();
			ConfigManager.Config.UpgradeConfig();
			ConfigManager.Config.ApplyConfig();

			DebugWorkspaceManager.Load();
			EmuApi.Pause();

			//Stop(true) (Ctrl+C, emu.stop(), power off) sends EmulationStopped.
			//Loading another ROM (socket LOADROM) stops the old console without it.
			bool stopRequested = false;
			NotificationListener listener = new();
			listener.OnNotification += (e) => {
				if(e.NotificationType == ConsoleNotificationType.EmulationStopped) {
					stopRequested = true;
				}
			};

			if(OperatingSystem.IsWindows()) {
				Console.CancelKeyPress += (sender, e) => {
					e.Cancel = true;
					InstanceLog.QuitRequested("Ctrl+C: stopping");
					EmuApi.Stop();
				};
			}
			//SIGINT/SIGTERM/SIGHUP stop emulation (so the battery file is saved); the loop
			//below then releases the core normally instead of the runtime calling exit()
			//underneath it. A second signal or a stuck shutdown (20 s) exits immediately.
			ShutdownGuard.RegisterSignalHandlers(signal => {
				InstanceLog.QuitRequested($"received {signal}: stopping");
				EmuApi.Stop();
			});

			if(!LoadFiles(cmdLine)) {
				listener.Dispose();
				EmuApi.Release();
				return -1;
			}

			foreach(string luaScript in cmdLine.LuaScriptsToLoad) {
				LoadScriptHeadless(luaScript);
			}

			EmuApi.Resume();

			WaitForStop(() => stopRequested);

			int stopCode = EmuApi.GetStopCode();
			InstanceLog.QuitRequested($"emulation stopped (stop code {stopCode})");
			listener.Dispose();
			EmuApi.Release();
			return stopCode;
		}

		private static void WaitForStop(Func<bool> stopRequested)
		{
			//IsRunning() is briefly false while a ROM swap replaces the console,
			//so only treat it as a stop once it stays false for a full second.
			int stoppedPolls = 0;
			while(!stopRequested() && stoppedPolls < 4) {
				Thread.Sleep(250);
				stoppedPolls = EmuApi.IsRunning() ? 0 : stoppedPolls + 1;
			}
		}

		private static bool LoadFiles(CommandLineHelper cmdLine)
		{
			string? romFile = null;
			string? patchFile = null;
			List<string> saveStates = new();
			List<string> movieFiles = new();

			foreach(string file in cmdLine.FilesToLoad) {
				string ext = Path.GetExtension(file).ToLowerInvariant();
				if(FolderHelper.IsRomFile(file) || FolderHelper.IsProjectFile(file)) {
					romFile ??= file;
					continue;
				}
				if(ext == ".ips" || ext == ".bps" || ext == ".ups") {
					patchFile ??= file;
					continue;
				}
				if(ext == "." + FileDialogHelper.MesenSaveStateExt) {
					saveStates.Add(file);
					continue;
				}
				if(ext == "." + FileDialogHelper.MesenMovieExt) {
					movieFiles.Add(file);
					continue;
				}
				if(FolderHelper.IsArchiveFile(file)) {
					Console.WriteLine($"Headless mode: archive files require UI selection, skipping '{file}'.");
					continue;
				}

				Console.WriteLine($"Headless mode: unsupported file '{file}'.");
			}

			if(cmdLine.LoadLastSessionRequested && romFile == null) {
				EmuApi.ExecuteShortcut(new ExecuteShortcutParams() { Shortcut = EmulatorShortcut.LoadLastSession });
			} else if(romFile != null) {
				EmuApi.LoadRom(romFile, patchFile ?? string.Empty);
			} else {
				Console.WriteLine("Headless mode: no ROM specified.");
				return false;
			}

			foreach(string stateFile in saveStates) {
				EmuApi.LoadStateFile(stateFile);
			}

			foreach(string movieFile in movieFiles) {
				RecordApi.MoviePlay(movieFile);
			}

			return true;
		}

		private static void LoadScriptHeadless(string luaScript)
		{
			string? content = FileHelper.ReadAllText(luaScript);
			if(string.IsNullOrEmpty(content)) {
				return;
			}

			string name = Path.GetFileName(luaScript);
			string path = (Path.GetDirectoryName(luaScript) ?? Program.OriginalFolder) + Path.DirectorySeparatorChar;
			DebugApi.LoadScript(name.Length == 0 ? "DefaultName" : name, path, content, -1);
		}
	}
}
