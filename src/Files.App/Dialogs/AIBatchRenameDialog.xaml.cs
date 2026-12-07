// Copyright (c) Files Community
// Licensed under the MIT License.
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace Files.App.Dialogs
{
	public sealed partial class AIBatchRenameDialog : ContentDialog, IDialog<AIBatchRenameDialogViewModel>
	{
		private FrameworkElement RootAppElement
		{
			[DynamicWindowsRuntimeCast(typeof(FrameworkElement))]
			get => (FrameworkElement)MainWindow.Instance.Content;
		}

		public AIBatchRenameDialogViewModel ViewModel
		{
			get => (AIBatchRenameDialogViewModel)DataContext;
			set => DataContext = value;
		}

		public AIBatchRenameDialog()
		{
			InitializeComponent();
		}

		public new async Task<DialogResult> ShowAsync()
		{
			return (DialogResult)await base.ShowAsync();
		}
	}
}
