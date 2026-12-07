using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Mesen.ViewModels;
using System.Threading.Tasks;

namespace Mesen.Windows
{
	public partial class StateLibraryWindow : MesenWindow
	{
		public StateLibraryWindow()
		{
			InitializeComponent();
			DataContext = new StateLibraryViewModel();
		}

		private void InitializeComponent()
		{
			AvaloniaXamlLoader.Load(this);
		}

		private void OnCloseClick(object? sender, RoutedEventArgs e)
		{
			Close();
		}

		private async void OnListBoxDoubleTapped(object? sender, TappedEventArgs e)
		{
			if(await TryLoadSelectedAsync()) {
				Close();
			}
		}

		private async void OnLoadClick(object? sender, RoutedEventArgs e)
		{
			await TryLoadSelectedAsync();
		}

		/// <summary>Load the selected state; a missing or different rom_sha1 needs an explicit yes first.</summary>
		private async Task<bool> TryLoadSelectedAsync()
		{
			var vm = DataContext as StateLibraryViewModel;
			if(vm?.SelectedState == null) {
				return false;
			}
			string? warning = vm.LoadWarning();
			if(warning != null) {
				DialogResult answer = await MessageBox.Show(this, warning, "Oracle State Library", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
				if(answer != DialogResult.Yes) {
					return false;
				}
			}
			vm.LoadSelected();
			return true;
		}

		private async void OnDeleteClick(object? sender, RoutedEventArgs e)
		{
			var vm = DataContext as StateLibraryViewModel;
			if(vm?.SelectedState == null) {
				return;
			}
			DialogResult answer = await MessageBox.Show(this,
				$"Delete '{vm.SelectedState.Label}'? This removes the .mss, its .png and its library entry, and cannot be undone.",
				"Oracle State Library", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
			if(answer == DialogResult.Yes) {
				vm.DeleteSelected();
			}
		}
	}
}
