// Copyright (c) Files Community
// SPDX-License-Identifier: MPL-2.0

using Microsoft.Extensions.Logging;

namespace Files.App.ViewModels.Dialogs
{
	/// <summary>
	/// Backs the dialog that downloads the local AI model: offers the sizes this PC can run, with the
	/// best fit preselected, and downloads the chosen one with progress.
	/// </summary>
	public sealed partial class LocalModelDialogViewModel : ObservableObject
	{
		private CancellationTokenSource? _downloadCts;

		public ObservableCollection<LocalModelOption> Options { get; } = [];

		/// <summary>The model already downloaded, if any.</summary>
		public LocalModelInfo? InstalledModel { get; private set; }

		public bool IsInstalled => InstalledModel is not null;

		public string InstalledText => InstalledModel is { } model
			? string.Format(Strings.LocalModelInstalled.GetLocalizedResource(), model.DisplayName, LocalModelOption.FormatSize(model.SizeBytes))
			: string.Empty;

		private LocalModelOption? _SelectedOption;
		public LocalModelOption? SelectedOption
		{
			get => _SelectedOption;
			set
			{
				if (SetProperty(ref _SelectedOption, value))
					OnPropertyChanged(nameof(CanDownload));
			}
		}

		private bool _IsDownloading;
		public bool IsDownloading
		{
			get => _IsDownloading;
			private set
			{
				if (SetProperty(ref _IsDownloading, value))
				{
					OnPropertyChanged(nameof(CanDownload));
					OnPropertyChanged(nameof(CanChoose));
				}
			}
		}

		public bool CanChoose => !IsDownloading;

		public bool CanDownload => !IsDownloading && SelectedOption is not null && SelectedOption.Model != InstalledModel;

		private double _Progress;
		public double Progress { get => _Progress; private set => SetProperty(ref _Progress, value); }

		private string _ProgressText = string.Empty;
		public string ProgressText { get => _ProgressText; private set => SetProperty(ref _ProgressText, value); }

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

		public LocalModelDialogViewModel()
		{
			InstalledModel = LocalLanguageModel.InstalledModel;

			var (options, recommended) = LocalLanguageModel.GetOptions();
			// Options are largest first, so the ones before the recommended one are larger
			var isLarger = true;
			foreach (var model in options)
			{
				var isRecommended = model == recommended;
				isLarger &= !isRecommended;
				Options.Add(new(model, isRecommended, isLarger));
			}

			SelectedOption = Options.FirstOrDefault(option => option.Model == InstalledModel)
				?? Options.FirstOrDefault(option => option.IsRecommended);
		}

		/// <summary>Downloads the selected model. Returns whether it finished.</summary>
		public async Task<bool> DownloadAsync()
		{
			if (SelectedOption is not { } option || IsDownloading)
				return false;

			_downloadCts = new CancellationTokenSource();
			ErrorMessage = null;
			IsDownloading = true;
			UpdateProgress(option.Model, 0);

			try
			{
				// Created here so updates come back on the UI thread; the download itself runs off it
				var progress = new Progress<double>(value => UpdateProgress(option.Model, value));
				var token = _downloadCts.Token;
				await Task.Run(() => LocalLanguageModel.DownloadAsync(option.Model, progress, token), token);
				return true;
			}
			catch (OperationCanceledException)
			{
				return false;
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "Local language model download failed");
				ErrorMessage = Strings.LocalModelDownloadFailed.GetLocalizedResource();
				return false;
			}
			finally
			{
				IsDownloading = false;
				_downloadCts.Dispose();
				_downloadCts = null;
			}
		}

		public void CancelDownload()
			=> _downloadCts?.Cancel();

		public Task RemoveAsync()
			=> LocalLanguageModel.RemoveAsync();

		private void UpdateProgress(LocalModelInfo model, double value)
		{
			Progress = value * 100;
			ProgressText = string.Format(
				Strings.LocalModelDownloadProgress.GetLocalizedResource(),
				LocalModelOption.FormatSize((long)(model.SizeBytes * value)),
				LocalModelOption.FormatSize(model.SizeBytes));
		}
	}

	/// <summary>One model size offered in <see cref="LocalModelDialogViewModel"/>.</summary>
	/// <param name="IsLargerThanRecommended">Whether this is more accurate but slower than the recommended size on this PC.</param>
	public sealed record LocalModelOption(LocalModelInfo Model, bool IsRecommended, bool IsLargerThanRecommended)
	{
		public string Title => $"{Model.DisplayName} ({FormatSize(Model.SizeBytes)})";

		public string Description => (IsRecommended
			? Strings.LocalModelRecommended
			: IsLargerThanRecommended ? Strings.LocalModelSlower : Strings.LocalModelFaster).GetLocalizedResource();

		public static string FormatSize(long bytes)
			=> $"{bytes / 1_000_000_000d:0.0} GB";
	}
}
