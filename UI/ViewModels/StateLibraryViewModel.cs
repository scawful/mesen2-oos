using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Mesen.Utilities;
using Mesen.Interop;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace Mesen.ViewModels
{
	public class StateLibraryViewModel : ViewModelBase
	{
		[Reactive] public ObservableCollection<OracleStateEntry> States { get; set; } = new();
		[Reactive] public OracleStateEntry? SelectedState { get; set; }

		public StateLibraryViewModel()
		{
			Refresh();
		}

		public void Refresh()
		{
			var manifest = OracleStateLibrary.GetManifest();
			foreach(OracleStateEntry entry in manifest.Entries) {
				string png = System.IO.Path.ChangeExtension(OracleStateLibrary.GetFullPath(entry), ".png");
				try {
					entry.Thumbnail = System.IO.File.Exists(png) ? new Avalonia.Media.Imaging.Bitmap(png) : null;
				} catch(Exception) {
					entry.Thumbnail = null;
				}
			}
			States = new ObservableCollection<OracleStateEntry>(manifest.Entries);
		}

		/// <summary>Null when the selected state matches the loaded ROM (rom_sha1); otherwise why loading needs confirmation.</summary>
		public string? LoadWarning()
		{
			if(SelectedState == null) {
				return null;
			}
			string loaded = (EmuApi.GetRomHash(HashType.Sha1) ?? "").Trim();
			if(string.IsNullOrEmpty(SelectedState.RomSha1)) {
				return $"'{SelectedState.Label}' has no ROM hash, so it may come from another build. Load it anyway?";
			}
			if(!OracleSharedData.RomCompatible(SelectedState.RomSha1, loaded)) {
				return $"'{SelectedState.Label}' was saved on ROM {Short(SelectedState.RomSha1)}, but the loaded ROM is {Short(loaded)}. "
					+ "Loading it can crash or corrupt the game. Load it anyway?";
			}
			return null;
		}

		private static string Short(string sha1) => sha1.Length >= 8 ? sha1[..8].ToLowerInvariant() : "(unknown)";

		public void LoadSelected()
		{
			if (SelectedState != null) {
				string path = OracleStateLibrary.GetFullPath(SelectedState);
				EmuApi.LoadStateFile(path);
			}
		}

		public void DeleteSelected()
		{
			if (SelectedState != null) {
				OracleStateLibrary.DeleteState(SelectedState.Id);
				Refresh();
			}
		}
	}
}
