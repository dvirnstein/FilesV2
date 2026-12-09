// Copyright (c) Files Community
// SPDX-License-Identifier: MPL-2.0

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace Files.App.Dialogs
{
	public sealed partial class LocalModelDialog : ContentDialog, IDialog<LocalModelDialogViewModel>
	{
		private FrameworkElement RootAppElement
		{
			[DynamicWindowsRuntimeCast(typeof(FrameworkElement))]
			get => (FrameworkElement)MainWindow.Instance.Content;
		}

		public LocalModelDialogViewModel ViewModel
		{
			get => (LocalModelDialogViewModel)DataContext;
			set
			{
				DataContext = value;
				SecondaryButtonText = value.IsInstalled ? Strings.LocalModelRemove.GetLocalizedResource() : string.Empty;
			}
		}

		public LocalModelDialog()
		{
			InitializeComponent();
		}

		// Callers check LocalLanguageModel.IsInstalled afterwards rather than the result, since the
		// dialog closes itself once the download finishes
		public new async Task<DialogResult> ShowAsync()
		{
			return (DialogResult)await base.ShowAsync();
		}

		private async void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
		{
			// Stay open, with Cancel available, while downloading; close once it finishes
			args.Cancel = true;
			if (await ViewModel.DownloadAsync())
				Hide();
		}

		private async void ContentDialog_SecondaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
		{
			var deferral = args.GetDeferral();
			try
			{
				await ViewModel.RemoveAsync();
			}
			finally
			{
				deferral.Complete();
			}
		}

		private void ContentDialog_CloseButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
			=> ViewModel.CancelDownload();
	}
}
