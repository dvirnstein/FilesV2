// Copyright (c) Files Community
// Licensed under the MIT License.

namespace Files.App.Actions
{
	[GeneratedRichCommand]
	internal sealed partial class AIRenameAction : ObservableObject, IAction
	{
		private readonly IContentPageContext context;

		public string Label
			=> Strings.AIRename.GetLocalizedResource();

		public string Description
			=> Strings.AIRenameDescription.GetLocalizedResource();

		public ActionCategory Category
			=> ActionCategory.FileSystem;

		public RichGlyph Glyph
			=> new(themedIconStyle: "App.ThemedIcons.Rename");

		// Only offered when a selection exists on a page that supports renaming and a model is
		// available or can be downloaded, so the command stays hidden where it cannot run.
		public bool IsExecutable =>
			context.ShellPage is not null &&
			IsPageTypeValid() &&
			context.ShellPage.SlimContentPage is not null &&
			context.HasSelection &&
			AIFileRenameService.IsSupported();

		public AIRenameAction()
		{
			context = Ioc.Default.GetRequiredService<IContentPageContext>();

			context.PropertyChanged += Context_PropertyChanged;
		}

		public async Task ExecuteAsync(object? parameter = null)
		{
			var dialogService = Ioc.Default.GetRequiredService<IDialogService>();

			// Without the Windows model, the local one has to be downloaded first
			if (!AIFileRenameService.IsAvailable())
			{
				await dialogService.ShowDialogAsync(new LocalModelDialogViewModel());
				if (!AIFileRenameService.IsAvailable())
					return;
			}

			var viewModel = new AIBatchRenameDialogViewModel();
			await dialogService.ShowDialogAsync(viewModel);
		}

		private bool IsPageTypeValid()
		{
			return
				context.PageType != ContentPageTypes.None &&
				context.PageType != ContentPageTypes.Home &&
				context.PageType != ContentPageTypes.RecycleBin &&
				context.PageType != ContentPageTypes.ZipFolder &&
				context.PageType != ContentPageTypes.ReleaseNotes &&
				context.PageType != ContentPageTypes.Settings;
		}

		private void Context_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
		{
			switch (e.PropertyName)
			{
				case nameof(IContentPageContext.ShellPage):
				case nameof(IContentPageContext.PageType):
				case nameof(IContentPageContext.HasSelection):
				case nameof(IContentPageContext.SelectedItems):
					OnPropertyChanged(nameof(IsExecutable));
					break;
			}
		}
	}
}
