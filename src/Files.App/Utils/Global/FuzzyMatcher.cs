// Copyright (c) Files Community
// Licensed under the MIT License.

namespace Files.App.Utils
{
	/// <summary>
	/// Provides fuzzy (subsequence) string matching with relevance scoring, used to rank
	/// command palette suggestions so the best match surfaces first.
	/// </summary>
	/// <remarks>
	/// A query matches a target when every query character appears in the target, in order,
	/// but not necessarily contiguously (e.g. "nf" matches "New folder"). The returned score
	/// rewards contiguous runs, matches at word boundaries and camelCase humps, and matches
	/// near the start of the target, while penalizing gaps. A higher score is a better match.
	/// Matching is case-insensitive.
	/// </remarks>
	public static class FuzzyMatcher
	{
		// Baseline awarded for every matched character.
		private const int MatchBonus = 4;

		// Added when a matched character immediately follows the previously matched one.
		private const int ConsecutiveBonus = 15;

		// Added when a match lands at the start of a word (string start, after a separator, or a camelCase hump).
		private const int WordStartBonus = 10;

		// Added once when the first query character matches the first target character.
		private const int FirstCharBonus = 8;

		// Subtracted per character of distance from the target start to the first match (capped).
		private const int LeadingGapPenalty = 3;
		private const int LeadingGapCap = 6;

		// Subtracted per unmatched character in a gap between two matches (capped per gap).
		private const int GapPenalty = 1;
		private const int GapCap = 4;

		// Whole-target bonuses that keep literal matches ahead of scattered subsequence matches.
		private const int PrefixBonus = 20;
		private const int SubstringBonus = 10;
		private const int ExactBonus = 15;

		/// <summary>
		/// Scores a single <paramref name="query"/> against a single <paramref name="target"/>.
		/// </summary>
		/// <returns>
		/// A relevance score (higher is better), or <see langword="null"/> when <paramref name="query"/>
		/// is not a subsequence of <paramref name="target"/>. An empty query scores 0 (matches anything).
		/// </returns>
		public static int? Score(string? query, string? target)
		{
			if (string.IsNullOrEmpty(query))
				return 0;
			if (string.IsNullOrEmpty(target))
				return null;

			int queryIndex = 0;
			int score = 0;
			int firstMatchIndex = -1;
			int previousMatchIndex = -1;

			for (int targetIndex = 0; targetIndex < target!.Length && queryIndex < query!.Length; targetIndex++)
			{
				if (char.ToLowerInvariant(target[targetIndex]) != char.ToLowerInvariant(query[queryIndex]))
					continue;

				if (firstMatchIndex < 0)
					firstMatchIndex = targetIndex;

				int charScore = MatchBonus;

				if (previousMatchIndex >= 0 && targetIndex == previousMatchIndex + 1)
					charScore += ConsecutiveBonus;

				bool atStart = targetIndex == 0;
				bool afterSeparator = targetIndex > 0 && IsSeparator(target[targetIndex - 1]);
				bool camelHump = targetIndex > 0 && char.IsLower(target[targetIndex - 1]) && char.IsUpper(target[targetIndex]);
				if (atStart || afterSeparator || camelHump)
					charScore += WordStartBonus;

				if (targetIndex == 0 && queryIndex == 0)
					charScore += FirstCharBonus;

				if (previousMatchIndex >= 0)
				{
					int gap = targetIndex - previousMatchIndex - 1;
					if (gap > 0)
						charScore -= GapPenalty * Math.Min(gap, GapCap);
				}

				score += charScore;
				previousMatchIndex = targetIndex;
				queryIndex++;
			}

			// Not every query character was matched: not a subsequence.
			if (queryIndex < query!.Length)
				return null;

			if (firstMatchIndex > 0)
				score -= LeadingGapPenalty * Math.Min(firstMatchIndex, LeadingGapCap);

			int literalIndex = target.IndexOf(query, StringComparison.OrdinalIgnoreCase);
			if (literalIndex == 0)
				score += PrefixBonus;
			else if (literalIndex > 0)
				score += SubstringBonus;

			if (literalIndex == 0 && target.Length == query.Length)
				score += ExactBonus;

			// Slightly prefer shorter targets when scores are otherwise close.
			score -= target.Length / 8;

			return score;
		}

		/// <summary>
		/// Scores a <paramref name="query"/> against several candidate <paramref name="targets"/>
		/// (for example a command's description, label and code) and returns the best score.
		/// </summary>
		/// <returns>The highest score across all targets, or <see langword="null"/> when none match.</returns>
		public static int? ScoreBest(string? query, params string?[] targets)
		{
			int? best = null;

			foreach (var target in targets)
			{
				var score = Score(query, target);
				if (score is int value && (best is null || value > best.Value))
					best = value;
			}

			return best;
		}

		private static bool IsSeparator(char c)
			=> c is ' ' or '-' or '_' or '.' or '/' or '\\' or ':';
	}
}
