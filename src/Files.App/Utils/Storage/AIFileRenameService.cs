// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.Windows.AI;
using Microsoft.Windows.AI.Text;
using System.Text;
using System.Text.Json;
using Windows.ApplicationModel;

namespace Files.App.Utils.Storage
{
	/// <summary>
	/// Produces suggested file names from a natural-language instruction using the on-device
	/// Windows language model, or <see cref="LocalLanguageModel"/> where that is unavailable. Keeps its
	/// own model and context so it does not interfere with <see cref="NaturalLanguageSearch"/>, which
	/// prompts the same model for a different task.
	/// </summary>
	public static class AIFileRenameService
	{
		private const string SystemPrompt = """
			You rename files. You are given an instruction and a numbered list of current file names (without extensions).
			Reply with only a JSON array of strings: the new name for each file, in the same order, one per input, with exactly the same number of items.
			Do not include file extensions, paths, numbering prefixes you were not asked for, or any text outside the JSON array.
			Keep every name valid for Windows: no \ / : * ? " < > | characters, and do not use a reserved name such as CON, PRN, AUX, NUL, COM1 or LPT1.
			If the instruction does not change a file, repeat its current name unchanged. Keep names concise.

			Instruction: make them lowercase and replace spaces with hyphens
			Files:
			1. My Vacation Photo
			2. Budget Report
			["my-vacation-photo","budget-report"]

			Instruction: name them chapter 1, chapter 2 and so on in order
			Files:
			1. intro
			2. methods
			3. results
			["Chapter 1","Chapter 2","Chapter 3"]

			Instruction: add the year 2026 at the end
			Files:
			1. Invoice Acme
			["Invoice Acme 2026"]
			""";

		private const string LanguageModelFeatureId = "com.microsoft.windows.ai.languagemodel";

		private const string LocalTaskKey = "rename";

		// FilesDev token; release builds use the one injected by the CI workflow.
		// Mirrors NaturalLanguageSearch; the unlock attestation is not a secret.
		private const string DevLafToken = "RapDMzls5MTMoiKTQZZ3mg==";

		private static readonly SemaphoreSlim _modelLock = new(1, 1);
		private static LanguageModel? _model;
		private static LanguageModelContext? _context;
		private static Availability _availability;

		private enum Availability
		{
			Unknown,
			Available,
			Unavailable,
		}

		/// <summary>
		/// Returns whether a language model can run renames: the Windows on-device model, or the local
		/// CPU model once it is downloaded.
		/// </summary>
		public static bool IsAvailable()
			=> IsWindowsModelAvailable() || LocalLanguageModel.IsInstalled;

		/// <summary>
		/// Returns whether a language model is available or can be downloaded, so callers can offer the
		/// feature and prompt for the download on first use.
		/// </summary>
		public static bool IsSupported()
			=> IsWindowsModelAvailable() || LocalLanguageModel.IsSupported;

		/// <summary>
		/// Loads the local model in the background so the first suggestion comes sooner. Does nothing
		/// when the Windows model is used, which loads quickly.
		/// </summary>
		public static void Prewarm()
		{
			if (!IsWindowsModelAvailable())
				LocalLanguageModel.Prewarm(LocalTaskKey, SystemPrompt);
		}

		/// <summary>
		/// Returns whether the Windows on-device language model is present and ready. Cheap after the
		/// first call; the result is cached.
		/// </summary>
		private static bool IsWindowsModelAvailable()
		{
			if (_availability is not Availability.Unknown)
				return _availability is Availability.Available;

			try
			{
				if (!TryUnlockFeature())
				{
					_availability = Availability.Unavailable;
					return false;
				}

				var readyState = LanguageModel.GetReadyState();

				// NotReady means the model can be made ready (e.g. still downloading); leave the
				// availability Unknown so a later call can re-check rather than latching Unavailable.
				if (readyState is AIFeatureReadyState.NotReady)
					return false;

				_availability = readyState is AIFeatureReadyState.Ready ? Availability.Available : Availability.Unavailable;
				return readyState is AIFeatureReadyState.Ready;
			}
			catch (Exception ex)
			{
				_availability = Availability.Unavailable;
				App.Logger.LogInformation(ex, "AI rename unavailable");
				return false;
			}
		}

		/// <summary>
		/// Suggests a new name for each of <paramref name="currentNames"/> (extensionless) following
		/// <paramref name="instruction"/>.
		/// </summary>
		/// <returns>
		/// One suggested name per input, in the same order, or <see langword="null"/> if the model is
		/// unavailable, the request is cancelled, or the reply cannot be parsed into the expected count.
		/// </returns>
		public static async Task<IReadOnlyList<string>?> SuggestNamesAsync(IReadOnlyList<string> currentNames, string instruction, CancellationToken token)
		{
			if (currentNames.Count is 0 || string.IsNullOrWhiteSpace(instruction))
				return null;

			if (!IsWindowsModelAvailable())
				return LocalLanguageModel.IsInstalled ? await SuggestNamesLocallyAsync(currentNames, instruction, token) : null;

			try
			{
				await _modelLock.WaitAsync(token);
			}
			catch (OperationCanceledException)
			{
				return null;
			}

			try
			{
				var (model, context) = await GetModelAndContextAsync();

				var options = new LanguageModelOptions() { Temperature = 0f, TopK = 1 };
				var result = await model.GenerateResponseAsync(context, BuildRequest(currentNames, instruction), options).AsTask(token);

				if (result.Status is not LanguageModelResponseStatus.Complete)
				{
					App.Logger.LogInformation("AI rename response failed: {Status}, {Error}", result.Status, result.ExtendedError?.Message);

					// Drop the possibly-wedged model/context so the next attempt rebuilds them.
					_context?.Dispose();
					_context = null;
					_model?.Dispose();
					_model = null;
					return null;
				}

				return ParseNames(result.Text, currentNames.Count);
			}
			catch (OperationCanceledException)
			{
				return null;
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "AI rename failed");
				return null;
			}
			finally
			{
				_modelLock.Release();
			}
		}

		private static async Task<IReadOnlyList<string>?> SuggestNamesLocallyAsync(IReadOnlyList<string> currentNames, string instruction, CancellationToken token)
		{
			// Constrain the reply to a JSON array of exactly one valid file name per input
			var grammar = new StringBuilder("root ::= \"[\" name");
			for (int i = 1; i < currentNames.Count; i++)
				grammar.Append(" \",\" \" \"? name");

			grammar.Append(" \"]\"\nname ::= ").Append(LocalLanguageModel.FileNameStringRule);

			// Room for each name to grow to about twice its length, plus quotes and separators
			var maxTokens = currentNames.Sum(name => name.Length) + currentNames.Count * 16 + 8;

			try
			{
				var response = await LocalLanguageModel.GenerateAsync(LocalTaskKey, SystemPrompt, BuildRequest(currentNames, instruction), grammar.ToString(), maxTokens, token);
				return ParseNames(response, currentNames.Count);
			}
			catch (OperationCanceledException)
			{
				return null;
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "AI rename with the local model failed");
				return null;
			}
		}

		private static string BuildRequest(IReadOnlyList<string> currentNames, string instruction)
		{
			var request = new StringBuilder();
			request.Append("Instruction: ").AppendLine(instruction.Trim());
			request.AppendLine("Files:");
			for (int i = 0; i < currentNames.Count; i++)
				request.Append(i + 1).Append(". ").AppendLine(currentNames[i]);

			return request.ToString();
		}

		private static bool TryUnlockFeature()
		{
			var packageId = Package.Current.Id;
			var publisherId = packageId.FamilyName[(packageId.FamilyName.IndexOf('_') + 1)..];
			var access = LimitedAccessFeatures.TryUnlockFeature(
				LanguageModelFeatureId,
				packageId.Name is "FilesDev" ? DevLafToken : Constants.AutomatedWorkflowInjectionKeys.LanguageModelLafToken,
				$"{publisherId} has registered their use of {LanguageModelFeatureId} with Microsoft and agrees to the terms of use.");

			if (access.Status is LimitedAccessFeatureStatus.Available or LimitedAccessFeatureStatus.AvailableWithoutToken)
				return true;

			App.Logger.LogInformation("AI rename feature unlock failed: {Status}", access.Status);
			return false;
		}

		// Callers must hold _modelLock.
		private static async Task<(LanguageModel Model, LanguageModelContext Context)> GetModelAndContextAsync()
		{
			var model = _model ??= await LanguageModel.CreateAsync();
			var context = _context ??= await Task.Run(() => model.CreateContext(SystemPrompt));
			return (model, context);
		}

		/// <summary>
		/// Extracts the JSON string array from the model reply and returns it only when it holds
		/// exactly <paramref name="expectedCount"/> non-empty names.
		/// </summary>
		private static IReadOnlyList<string>? ParseNames(string? response, int expectedCount)
		{
			var start = response?.IndexOf('[') ?? -1;
			var end = response?.LastIndexOf(']') ?? -1;
			if (start < 0 || end <= start)
				return null;

			try
			{
				using var document = JsonDocument.Parse(response![start..(end + 1)]);
				if (document.RootElement.ValueKind is not JsonValueKind.Array)
					return null;

				var names = new List<string>(expectedCount);
				foreach (var element in document.RootElement.EnumerateArray())
				{
					if (element.ValueKind is not JsonValueKind.String)
						return null;

					var name = element.GetString();
					if (string.IsNullOrWhiteSpace(name))
						return null;

					names.Add(name.Trim());
				}

				return names.Count == expectedCount ? names : null;
			}
			catch (JsonException)
			{
				return null;
			}
		}
	}
}
