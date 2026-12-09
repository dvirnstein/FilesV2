// Copyright (c) Files Community
// Licensed under the MIT License.

using Windows.Storage;

namespace Files.App.ViewModels.Dialogs
{
	/// <summary>
	/// Backs the AI batch rename dialog: takes the current selection, asks the on-device language
	/// model for new names from a plain-language instruction, lets the user review and edit each
	/// proposed name, then applies the changes through the normal rename path so they are undoable.
	/// </summary>
	public sealed partial class AIBatchRenameDialogViewModel : ObservableObject
	{
		private readonly IContentPageContext context = Ioc.Default.GetRequiredService<IContentPageContext>();

		private CancellationTokenSource? _generateCts;

		/// <summary>
		/// The items to rename, in selection order, each pairing the original name with the proposed one.
		/// </summary>
		public ObservableCollection<AIRenameRow> Items { get; } = [];

		/// <summary>
		/// Whether the on-device model is present and ready. Bound to show an unavailable note.
		/// </summary>
		public bool IsModelAvailable { get; }

		/// <summary>Inverse of <see cref="IsModelAvailable"/>, bound to the unavailable info bar.</summary>
		public bool ShowUnavailableNote => !IsModelAvailable;

		private string _Instruction = string.Empty;
		public string Instruction
		{
			get => _Instruction;
			set
			{
				if (SetProperty(ref _Instruction, value))
					OnPropertyChanged(nameof(CanGenerate));
			}
		}

		private bool _IsGenerating;
		public bool IsGenerating
		{
			get => _IsGenerating;
			private set
			{
				if (SetProperty(ref _IsGenerating, value))
				{
					OnPropertyChanged(nameof(CanGenerate));
					OnPropertyChanged(nameof(CanApply));
				}
			}
		}

		private string? _ErrorMessage;
		public string? ErrorMessage
		{
			get => _ErrorMessage;
			private set
			{
				if (SetProperty(ref _ErrorMessage, value))
					OnPropertyChanged(nameof(HasError));
			}
		}

		public bool HasError => !string.IsNullOrEmpty(_ErrorMessage);

		/// <summary>Enabled when the model is ready, an instruction is present and no run is in flight.</summary>
		public bool CanGenerate => IsModelAvailable && !IsGenerating && !string.IsNullOrWhiteSpace(Instruction);

		/// <summary>Enabled when at least one name changed and every changed name is valid.</summary>
		public bool CanApply =>
			!IsGenerating &&
			Items.Any(row => row.HasChanged) &&
			Items.Where(row => row.HasChanged).All(row => row.IsValid);

		public IAsyncRelayCommand GenerateCommand { get; }
		public IAsyncRelayCommand CommitRenameCommand { get; }

		public AIBatchRenameDialogViewModel()
		{
			IsModelAvailable = AIFileRenameService.IsAvailable();
			if (IsModelAvailable)
				AIFileRenameService.Prewarm();

			foreach (var item in context.SelectedItems)
			{
				var row = AIRenameRow.FromListedItem(item);
				if (row is null)
					continue;

				row.PropertyChanged += Row_PropertyChanged;
				Items.Add(row);
			}

			GenerateCommand = new AsyncRelayCommand(GenerateAsync);
			CommitRenameCommand = new AsyncRelayCommand(CommitRenameAsync);
		}

		private void Row_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
		{
			if (e.PropertyName is nameof(AIRenameRow.ProposedName))
				OnPropertyChanged(nameof(CanApply));
		}

		private async Task GenerateAsync()
		{
			if (Items.Count is 0)
				return;

			_generateCts?.Cancel();
			_generateCts?.Dispose();
			_generateCts = new CancellationTokenSource();
			var token = _generateCts.Token;

			ErrorMessage = null;
			IsGenerating = true;

			try
			{
				var currentNames = Items.Select(row => row.BaseName).ToList();
				var suggestions = await AIFileRenameService.SuggestNamesAsync(currentNames, Instruction, token);

				if (token.IsCancellationRequested)
					return;

				if (suggestions is null)
				{
					ErrorMessage = IsModelAvailable
						? Strings.AIRenameFailed.GetLocalizedResource()
						: Strings.AIRenameUnavailable.GetLocalizedResource();
					return;
				}

				for (int i = 0; i < Items.Count && i < suggestions.Count; i++)
					Items[i].ProposedName = suggestions[i];
			}
			finally
			{
				IsGenerating = false;
			}
		}

		private async Task CommitRenameAsync()
		{
			if (context.ShellPage is null)
				return;

			foreach (var row in Items)
			{
				if (!row.HasChanged || !row.IsValid)
					continue;

				var itemType = row.IsFolder ? FilesystemItemType.Directory : FilesystemItemType.File;

				await context.ShellPage.FilesystemHelpers.RenameAsync(
					StorageHelpers.FromPathAndType(row.ItemPath, itemType),
					row.NewName,
					NameCollisionOption.GenerateUniqueName,
					registerHistory: true,
					showExtensionDialog: false);
			}
		}
	}

	/// <summary>
	/// A single row in the AI batch rename dialog: one selected item, its unchangeable extension,
	/// and the proposed new base name the user can edit.
	/// </summary>
	public sealed partial class AIRenameRow : ObservableObject
	{
		/// <summary>Full on-disk name before renaming, e.g. "report.pdf".</summary>
		public required string OriginalName { get; init; }

		/// <summary>Base name without extension that is sent to the model and edited, e.g. "report".</summary>
		public required string BaseName { get; init; }

		/// <summary>Extension kept as-is across the rename, e.g. ".pdf"; empty for folders and extensionless files.</summary>
		public required string Extension { get; init; }

		public required string ItemPath { get; init; }

		public required bool IsFolder { get; init; }

		private string _ProposedName = string.Empty;
		public string ProposedName
		{
			get => _ProposedName;
			set
			{
				if (SetProperty(ref _ProposedName, value))
				{
					OnPropertyChanged(nameof(NewName));
					OnPropertyChanged(nameof(HasChanged));
					OnPropertyChanged(nameof(IsValid));
				}
			}
		}

		/// <summary>The full proposed name including the preserved extension.</summary>
		public string NewName => ProposedName + Extension;

		/// <summary>Whether the proposed name differs from the original.</summary>
		public bool HasChanged => !string.Equals(NewName, OriginalName, StringComparison.Ordinal);

		/// <summary>Whether the proposed full name is a valid Windows file name.</summary>
		public bool IsValid => FilesystemHelpers.IsValidForFilename(NewName);

		/// <summary>
		/// Builds a row from a selected item, splitting its on-disk name into an editable base and a
		/// preserved extension. Returns <see langword="null"/> for an item without a usable path.
		/// </summary>
		public static AIRenameRow? FromListedItem(ListedItem item)
		{
			if (string.IsNullOrEmpty(item.ItemPath))
				return null;

			var isFolder = item.PrimaryItemAttribute is StorageItemTypes.Folder;
			var originalName = item.ItemNameRaw ?? item.Name ?? string.Empty;
			var extension = isFolder ? string.Empty : (item.FileExtension ?? string.Empty);

			// Only treat a trailing extension as removable when the name has a real stem before it,
			// so dotfiles such as ".gitignore" keep their whole name as the editable base.
			var baseName = extension.Length > 0
				&& originalName.Length > extension.Length
				&& originalName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
					? originalName[..^extension.Length]
					: originalName;

			if (baseName == originalName)
				extension = string.Empty;

			return new AIRenameRow
			{
				OriginalName = originalName,
				BaseName = baseName,
				Extension = extension,
				ItemPath = item.ItemPath,
				IsFolder = isFolder,
				ProposedName = baseName,
			};
		}
	}
}
