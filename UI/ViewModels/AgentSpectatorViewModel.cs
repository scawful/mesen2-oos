using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Mesen.Utilities;
using ReactiveUI.Fody.Helpers;

namespace Mesen.ViewModels
{
	public class AgentSpectatorViewModel : ViewModelBase
	{
		private const int MaxActions = 300;

		public ObservableCollection<AgentSessionInfo> Sessions { get; } = new();
		public ObservableCollection<string> Actions { get; } = new();

		[Reactive] public AgentSessionInfo? SelectedSession { get; set; }
		[Reactive] public string StatusText { get; set; } = "";
		[Reactive] public bool HasSessions { get; set; }
		[Reactive] public bool IsWatching { get; set; }
		[Reactive] public bool HasFrame { get; set; }
		/// <summary>Why the last watch ended; kept in the status line until the next watch starts.</summary>
		public string EndReason { get; private set; } = "";

		[Reactive] public string AgentText { get; set; } = "";
		[Reactive] public string PurposeText { get; set; } = "";
		[Reactive] public string StepText { get; set; } = "";
		[Reactive] public string RomText { get; set; } = "";
		[Reactive] public string FrameText { get; set; } = "";
		[Reactive] public string LocationText { get; set; } = "";
		[Reactive] public string HealthText { get; set; } = "";
		[Reactive] public string ItemsText { get; set; } = "";
		[Reactive] public string LinkText { get; set; } = "";
		[Reactive] public string InputText { get; set; } = "";
		[Reactive] public string VideoText { get; set; } = "";
		[Reactive] public bool IsPaused { get; set; }
		[Reactive] public bool IsDebugging { get; set; }
		[Reactive] public string BadgeText { get; set; } = "";

		/// <summary>Replaces the session list, keeping the current selection when it is still running.</summary>
		public void SetSessions(IReadOnlyList<AgentSessionInfo> sessions)
		{
			string? selected = SelectedSession?.SocketPath;
			int? selectedPid = SelectedSession?.Pid;
			bool same = sessions.Count == Sessions.Count
				&& sessions.Zip(Sessions).All(p => p.First.SocketPath == p.Second.SocketPath && p.First.Pid == p.Second.Pid);
			if(!same) {
				Sessions.Clear();
				foreach(AgentSessionInfo s in sessions) {
					Sessions.Add(s);
				}
				if(selected != null) {
					AgentSessionInfo? keep = Sessions.FirstOrDefault(s => s.SocketPath == selected && s.Pid == selectedPid);
					if(keep != null) {
						SelectedSession = keep;
					}
				}
			}
			HasSessions = Sessions.Count > 0;
			if(!IsWatching) {
				string prefix = EndReason.Length > 0 ? EndReason + "  " : "";
				StatusText = prefix + (HasSessions
					? $"{Sessions.Count} agent session{(Sessions.Count == 1 ? "" : "s")} running. Pick one to watch."
					: "No agent sessions are running. Sessions from native_session.py, or any Mesen that writes a status file beside its socket in /tmp, appear here.");
			}
		}

		public void BeginWatching(AgentSessionInfo info)
		{
			IsWatching = true;
			EndReason = "";
			Actions.Clear();
			AgentText = string.IsNullOrEmpty(info.Owner) ? info.Label : info.Owner + (string.IsNullOrEmpty(info.Lane) ? "" : $" ({info.Lane})");
			PurposeText = info.Purpose;
			StepText = info.Step;
			RomText = info.RomPath;
			FrameText = LocationText = HealthText = ItemsText = LinkText = InputText = VideoText = "";
			IsPaused = IsDebugging = false;
			BadgeText = AgentText;
		}

		public void EndWatching(string reason)
		{
			IsWatching = false;
			EndReason = reason;
			StatusText = reason;
		}

		public void ApplyOverlay(SpectatorOverlay o)
		{
			if(!string.IsNullOrEmpty(o.RomName)) {
				RomText = o.RomName;
			}
			StepText = o.Step;
			FrameText = $"Frame {o.Frame:N0} · {o.MeasuredFps:0} fps" + (o.Paused ? " · paused" : "");
			LocationText = o.Location;
			HealthText = o.Health;
			ItemsText = o.Items;
			LinkText = o.LinkPosition;
			InputText = o.LastInput;
			VideoText = o.Video;
			IsPaused = o.Paused;
			IsDebugging = o.Debugging;
			BadgeText = string.Join("  ·  ", new[] { AgentText, o.Step, o.Location }.Where(s => !string.IsNullOrEmpty(s)));
			foreach(string line in o.NewActions) {
				Actions.Add(line);
			}
			while(Actions.Count > MaxActions) {
				Actions.RemoveAt(0);
			}
		}
	}
}
