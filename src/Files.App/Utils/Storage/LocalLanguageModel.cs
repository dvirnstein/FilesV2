// Copyright (c) Files Community
// SPDX-License-Identifier: MPL-2.0

using LLama;
using LLama.Batched;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;
using Microsoft.Extensions.Logging;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Windows.Storage;

namespace Files.App.Utils.Storage
{
	/// <summary>
	/// A small language model that runs on the processor, used for the AI features when the Windows
	/// on-device model is unavailable (anything but a Copilot+ PC). The model file is downloaded on
	/// first use, after the user picks one of the sizes this PC can run.
	/// </summary>
	public static partial class LocalLanguageModel
	{
		/// <summary>The models offered, smallest first. All are Apache-2.0 licensed.</summary>
		public static IReadOnlyList<LocalModelInfo> Catalog { get; } =
		[
			new("qwen3-0.6b", "Qwen3 0.6B", "Qwen3-0.6B-Q8_0.gguf",
				"https://huggingface.co/Qwen/Qwen3-0.6B-GGUF/resolve/main/Qwen3-0.6B-Q8_0.gguf",
				"9465e63a22add5354d9bb4b99e90117043c7124007664907259bd16d043bb031", 639_446_688, MinCores: 1, IsQwen3: true),
			new("qwen2.5-1.5b", "Qwen2.5 1.5B", "qwen2.5-1.5b-instruct-q4_k_m.gguf",
				"https://huggingface.co/Qwen/Qwen2.5-1.5B-Instruct-GGUF/resolve/main/qwen2.5-1.5b-instruct-q4_k_m.gguf",
				"6a1a2eb6d15622bf3c96857206351ba97e1af16c30d7a74ee38970e434e9407e", 1_117_320_736, MinCores: 2, IsQwen3: false),
			new("qwen3-4b", "Qwen3 4B", "Qwen3-4B-Q4_K_M.gguf",
				"https://huggingface.co/Qwen/Qwen3-4B-GGUF/resolve/main/Qwen3-4B-Q4_K_M.gguf",
				"7485fe6f11af29433bc51cab58009521f205840f5b4ae3a32fa7f92e8534fdf5", 2_497_280_256, MinCores: 4, IsQwen3: true),
			new("qwen3-8b", "Qwen3 8B", "Qwen3-8B-Q4_K_M.gguf",
				"https://huggingface.co/Qwen/Qwen3-8B-GGUF/resolve/main/Qwen3-8B-Q4_K_M.gguf",
				"d98cdcbd03e17ce47681435b5150e34c1417f50b5c0019dd560e4882c5745785", 5_027_783_488, MinCores: 8, IsQwen3: true),
		];

		private const string SelectedModelKey = "LocalLanguageModelId";
		private const string DeclinedKey = "LocalLanguageModelDeclined";
		private const uint ContextSize = 4096;
		private static readonly TimeSpan IdleUnloadDelay = TimeSpan.FromMinutes(10);

		private static readonly SemaphoreSlim _lock = new(1, 1);
		private static readonly Dictionary<string, (string System, Conversation Prefix)> _prefixes = [];
		private static LLamaWeights? _weights;
		private static BatchedExecutor? _executor;
		private static LocalModelInfo? _loadedModel;
		private static Timer? _idleTimer;
		private static bool _isNativeConfigured;
		private static LocalHardwareInfo? _hardware;

		/// <summary>Raised on any thread after a model is downloaded or removed.</summary>
		public static event EventHandler? InstalledModelChanged;

		/// <summary>
		/// Whether this build ships the CPU runtime for the current platform (x64 and arm64 do; x86 doesn't).
		/// </summary>
		public static bool IsSupported { get; } =
			Directory.Exists(Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native"));

		public static string ModelsFolder => Path.Combine(ApplicationData.Current.LocalFolder.Path, "Models");

		/// <summary>The downloaded model, or <see langword="null"/> if none is.</summary>
		public static LocalModelInfo? InstalledModel
		{
			get
			{
				if (!IsSupported)
					return null;

				var selectedId = ApplicationData.Current.LocalSettings.Values[SelectedModelKey] as string;
				return Catalog.FirstOrDefault(model => model.Id == selectedId && File.Exists(GetPath(model)))
					?? Catalog.LastOrDefault(model => File.Exists(GetPath(model)));
			}
		}

		public static bool IsInstalled => InstalledModel is not null;

		/// <summary>Whether the user said no to the download prompt, so it isn't offered again unasked.</summary>
		public static bool HasDeclined
		{
			get => ApplicationData.Current.LocalSettings.Values[DeclinedKey] is true;
			set => ApplicationData.Current.LocalSettings.Values[DeclinedKey] = value;
		}

		public static LocalHardwareInfo Hardware => _hardware ??= LocalHardwareInfo.Detect();

		/// <summary>
		/// The models this PC has the memory for, largest first, with the one to preselect: the largest
		/// that its processor also runs at a usable speed. The smallest is always offered.
		/// </summary>
		public static (IReadOnlyList<LocalModelInfo> Options, LocalModelInfo Recommended) GetOptions()
		{
			var hardware = Hardware;
			var options = Catalog
				.Where((model, index) => index is 0 || model.EstimatedMemoryBytes <= hardware.TotalMemoryBytes / 2)
				.Reverse()
				.ToList();

			var recommended = options.FirstOrDefault(model =>
				hardware.PhysicalCores >= model.MinCores &&
				(model.MinCores <= 1 || hardware.HasAvx2))
				?? options[^1];

			return (options, recommended);
		}

		/// <summary>
		/// Downloads <paramref name="model"/> and checks it against its published SHA-256, then removes any
		/// other downloaded model. Reports progress from 0 to 1.
		/// </summary>
		public static async Task DownloadAsync(LocalModelInfo model, IProgress<double>? progress, CancellationToken token)
		{
			Directory.CreateDirectory(ModelsFolder);
			var path = GetPath(model);
			var partialPath = path + ".part";

			try
			{
				using var client = new HttpClient() { Timeout = Timeout.InfiniteTimeSpan };
				client.DefaultRequestHeaders.UserAgent.ParseAdd("Files-App");

				using var response = await client.GetAsync(model.Url, HttpCompletionOption.ResponseHeadersRead, token);
				response.EnsureSuccessStatusCode();
				var total = response.Content.Headers.ContentLength ?? model.SizeBytes;

				using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
				await using (var source = await response.Content.ReadAsStreamAsync(token))
				await using (var target = new FileStream(partialPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
				{
					var buffer = new byte[1 << 16];
					long received = 0;
					int read, reportedPermille = -1;
					while ((read = await source.ReadAsync(buffer, token)) > 0)
					{
						await target.WriteAsync(buffer.AsMemory(0, read), token);
						hash.AppendData(buffer, 0, read);
						received += read;

						// Report each tenth of a percent rather than every buffer
						var permille = (int)Math.Min(1000, received * 1000 / total);
						if (permille != reportedPermille)
						{
							reportedPermille = permille;
							progress?.Report(permille / 1000d);
						}
					}
				}

				if (!Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(model.Sha256, StringComparison.Ordinal))
					throw new InvalidDataException("The downloaded model doesn't match its published checksum.");

				await UnloadAsync();
				File.Move(partialPath, path, overwrite: true);
				ApplicationData.Current.LocalSettings.Values[SelectedModelKey] = model.Id;
				HasDeclined = false;

				foreach (var other in Catalog.Where(other => other != model))
					TryDelete(GetPath(other));
			}
			finally
			{
				TryDelete(partialPath);
			}

			InstalledModelChanged?.Invoke(null, EventArgs.Empty);
		}

		/// <summary>Deletes the downloaded model.</summary>
		public static async Task RemoveAsync()
		{
			await UnloadAsync();
			foreach (var model in Catalog)
				TryDelete(GetPath(model));

			ApplicationData.Current.LocalSettings.Values.Remove(SelectedModelKey);
			InstalledModelChanged?.Invoke(null, EventArgs.Empty);
		}

		/// <summary>
		/// Runs <paramref name="user"/> against <paramref name="system"/> and returns the reply, constrained to
		/// <paramref name="grammar"/> (GBNF, rule "root"). The system prompt is evaluated once per
		/// <paramref name="taskKey"/> and reused, so later requests only pay for the user text.
		/// </summary>
		/// <param name="lockTimeout">How long to wait behind another request before giving up, or <see langword="null"/> to wait.</param>
		/// <returns>The reply, or <see langword="null"/> if no model is installed or the request timed out waiting.</returns>
		public static async Task<string?> GenerateAsync(string taskKey, string system, string user, string grammar, int maxTokens, CancellationToken token, TimeSpan? lockTimeout = null)
		{
			if (!IsInstalled)
				return null;

			if (lockTimeout is { } timeout)
			{
				if (!await _lock.WaitAsync(timeout, token))
					return null;
			}
			else
			{
				await _lock.WaitAsync(token);
			}

			try
			{
				var (model, executor) = await EnsureLoadedAsync(token);
				var prefix = await GetPrefixAsync(executor, taskKey, system, token);

				using var conversation = prefix.Fork();
				conversation.Prompt($"{user}<|im_end|>\n<|im_start|>assistant\n{(model.IsQwen3 ? "<think>\n\n</think>\n\n" : string.Empty)}", false, true);

				using var pipeline = new DefaultSamplingPipeline() { Temperature = 0f, Grammar = new Grammar(grammar, "root") };
				var decoder = new StreamingTokenDecoder(executor.Context);
				var vocab = executor.Model.Vocab;

				for (int i = 0; i < maxTokens; i++)
				{
					await InferAsync(executor, token);

					var next = pipeline.Sample(executor.Context.NativeHandle, conversation.GetSampleIndex());
					if (next.IsEndOfGeneration(vocab))
						break;

					decoder.Add(next);
					conversation.Prompt(next);
				}

				return decoder.Read();
			}
			finally
			{
				ResetIdleTimer();
				_lock.Release();
			}
		}

		/// <summary>Loads the model and evaluates <paramref name="system"/> in the background, so the first request is quicker.</summary>
		public static void Prewarm(string taskKey, string system)
		{
			if (!IsInstalled)
				return;

			_ = Task.Run(async () =>
			{
				if (!await _lock.WaitAsync(0))
					return;

				try
				{
					var (_, executor) = await EnsureLoadedAsync(CancellationToken.None);
					await GetPrefixAsync(executor, taskKey, system, CancellationToken.None);
				}
				catch (Exception ex)
				{
					App.Logger.LogInformation(ex, "Local language model prewarm failed");
				}
				finally
				{
					ResetIdleTimer();
					_lock.Release();
				}
			});
		}

		// Callers must hold _lock
		private static async Task<(LocalModelInfo Model, BatchedExecutor Executor)> EnsureLoadedAsync(CancellationToken token)
		{
			var model = InstalledModel ?? throw new InvalidOperationException("No local language model is installed.");
			if (_executor is not null && _loadedModel == model)
				return (model, _executor);

			DisposeModel();

			if (!_isNativeConfigured)
			{
				// Pick the CPU build ourselves: LLamaSharp's own AVX detection reports none under NativeAOT,
				// which loads the slowest build. No GPU builds are shipped, so don't look for them.
				NativeLibraryConfig.All
					.WithCuda(false)
					.WithVulkan(false)
					.WithAvx(Hardware.AvxLevel)
					.WithAutoFallback(true);

				NativeLibraryConfig.All.WithLogCallback((level, message) =>
				{
					if (level is LLamaLogLevel.Error)
						App.Logger.LogWarning("llama.cpp: {Message}", message.TrimEnd());
				});
				_isNativeConfigured = true;
			}

			var stopwatch = Stopwatch.StartNew();
			var threads = Math.Max(1, Hardware.PhysicalCores);
			var parameters = new ModelParams(GetPath(model))
			{
				ContextSize = ContextSize,
				BatchSize = 512,
				SeqMax = 4,
				Threads = threads,
				BatchThreads = threads,
				GpuLayerCount = 0,
			};

			_weights = await LLamaWeights.LoadFromFileAsync(parameters, token);
			_executor = new BatchedExecutor(_weights, parameters, null);
			_loadedModel = model;

			App.Logger.LogInformation("Local language model {Model} loaded in {Elapsed} ms on {Threads} threads", model.Id, stopwatch.ElapsedMilliseconds, threads);
			return (model, _executor);
		}

		// Callers must hold _lock
		private static async Task<Conversation> GetPrefixAsync(BatchedExecutor executor, string taskKey, string system, CancellationToken token)
		{
			if (_prefixes.TryGetValue(taskKey, out var cached))
			{
				if (cached.System == system)
					return cached.Prefix;

				cached.Prefix.Dispose();
				_prefixes.Remove(taskKey);
			}

			var prefix = executor.Create();
			try
			{
				prefix.Prompt($"<|im_start|>system\n{system}<|im_end|>\n<|im_start|>user\n", true, true);
				await InferAsync(executor, token);
			}
			catch
			{
				prefix.Dispose();
				throw;
			}

			_prefixes[taskKey] = (system, prefix);
			return prefix;
		}

		private static async Task InferAsync(BatchedExecutor executor, CancellationToken token)
		{
			while (executor.BatchedTokenCount > 0)
			{
				var result = await executor.Infer(token);
				if (result is not DecodeResult.Ok)
					throw new InvalidOperationException($"Local language model inference failed: {result}");
			}
		}

		private static void ResetIdleTimer()
		{
			_idleTimer ??= new Timer(_ => _ = UnloadAsync());
			_idleTimer.Change(IdleUnloadDelay, Timeout.InfiniteTimeSpan);
		}

		private static async Task UnloadAsync()
		{
			await _lock.WaitAsync();
			try
			{
				DisposeModel();
			}
			finally
			{
				_lock.Release();
			}
		}

		// Callers must hold _lock
		private static void DisposeModel()
		{
			foreach (var (_, prefix) in _prefixes.Values)
				prefix.Dispose();

			_prefixes.Clear();
			_executor?.Dispose();
			_executor = null;
			_weights?.Dispose();
			_weights = null;
			_loadedModel = null;
		}

		private static string GetPath(LocalModelInfo model)
			=> Path.Combine(ModelsFolder, model.FileName);

		private static void TryDelete(string path)
		{
			try
			{
				if (File.Exists(path))
					File.Delete(path);
			}
			catch (Exception ex)
			{
				App.Logger.LogInformation(ex, "Couldn't delete {Path}", path);
			}
		}

		/// <summary>
		/// A GBNF rule body matching a JSON string that is a valid, non-empty Windows file name: none of
		/// \ / : * ? " &lt; &gt; |, and not starting with a space, dot, comma or bracket.
		/// </summary>
		public const string FileNameStringRule = """
			"\"" [^"\\/:*?<>|\x00-\x20\x5d.,] [^"\\/:*?<>|\x00-\x1f]* "\""
			""";

		/// <summary>A GBNF rule body matching any JSON string.</summary>
		public const string JsonStringRule = """
			"\"" ([^"\\\x00-\x1f] | "\\" ["\\/bfnrt])* "\""
			""";
	}

	/// <param name="MinCores">Physical cores below which the model is too slow to recommend.</param>
	/// <param name="IsQwen3">Whether the model thinks before answering unless given an empty thought.</param>
	public sealed record LocalModelInfo(string Id, string DisplayName, string FileName, string Url, string Sha256, long SizeBytes, int MinCores, bool IsQwen3)
	{
		/// <summary>Rough memory use once loaded: the weights plus the context and working buffers.</summary>
		public long EstimatedMemoryBytes => SizeBytes + SizeBytes / 4 + 512L * 1024 * 1024;
	}

	public sealed partial record LocalHardwareInfo(long TotalMemoryBytes, int PhysicalCores, AvxLevel AvxLevel)
	{
		/// <summary>Whether the processor has the vector instructions that make the larger models usable (arm64 always does).</summary>
		public bool HasAvx2 => AvxLevel >= AvxLevel.Avx2 || RuntimeInformation.ProcessArchitecture is Architecture.Arm64;

		public static LocalHardwareInfo Detect()
		{
			var cores = CountPhysicalCores();
			return new(
				GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
				cores > 0 ? cores : Math.Max(1, Environment.ProcessorCount / 2),
				DetectAvxLevel());
		}

		// Asks Windows rather than System.Runtime.Intrinsics, whose IsSupported checks report the compile-time
		// baseline (no AVX) in the NativeAOT release build
		private static AvxLevel DetectAvxLevel()
		{
			const uint PF_AVX_INSTRUCTIONS_AVAILABLE = 39;
			const uint PF_AVX2_INSTRUCTIONS_AVAILABLE = 40;
			const uint PF_AVX512F_INSTRUCTIONS_AVAILABLE = 41;

			if (RuntimeInformation.ProcessArchitecture is not Architecture.X64)
				return AvxLevel.None;

			return IsProcessorFeaturePresent(PF_AVX512F_INSTRUCTIONS_AVAILABLE) ? AvxLevel.Avx512
				: IsProcessorFeaturePresent(PF_AVX2_INSTRUCTIONS_AVAILABLE) ? AvxLevel.Avx2
				: IsProcessorFeaturePresent(PF_AVX_INSTRUCTIONS_AVAILABLE) ? AvxLevel.Avx
				: AvxLevel.None;
		}

		[LibraryImport("kernel32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static partial bool IsProcessorFeaturePresent(uint processorFeature);

		private static int CountPhysicalCores()
		{
			const int RelationProcessorCore = 0;

			uint length = 0;
			GetLogicalProcessorInformationEx(RelationProcessorCore, null, ref length);
			if (length is 0)
				return 0;

			var buffer = new byte[length];
			if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref length))
				return 0;

			// Each entry starts with its Relationship and Size as 32-bit values
			int count = 0;
			for (int offset = 0; offset + 8 <= length; offset += BitConverter.ToInt32(buffer, offset + 4))
			{
				count++;
				if (BitConverter.ToInt32(buffer, offset + 4) <= 0)
					break;
			}

			return count;
		}

		[LibraryImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static partial bool GetLogicalProcessorInformationEx(int relationshipType, byte[]? buffer, ref uint returnedLength);
	}
}
