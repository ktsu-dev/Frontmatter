// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Frontmatter;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;

/// <summary>
/// Provides methods for processing and manipulating YAML frontmatter in markdown files.
/// </summary>
public static class Frontmatter
{
	/// <summary>
	/// The delimiter that marks the beginning and end of a frontmatter section.
	/// </summary>
	private const string FrontmatterDelimiter = "---";
	private const string DocumentEndMarker = "...";

	/// <summary>
	/// The byte order mark a document may begin with when it was decoded without stripping it.
	/// </summary>
	private const char ByteOrderMark = '\uFEFF';

	/// <summary>
	/// Cache for processed frontmatter to avoid repeated processing of identical content.
	/// Keyed by the document text together with the option flags it was processed under, so a cache
	/// hit means the input really is identical rather than merely hashing alike. It holds whole documents,
	/// so it is bounded to keep a long-running host from holding every document it has processed.
	/// </summary>
	internal static readonly BoundedCache<(string Content, uint Options), string> ProcessedFrontmatterCache = new(capacity: 256);

	/// <summary>
	/// Combines multiple frontmatter sections in a markdown document into a single frontmatter section.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <returns>A string containing the markdown document with combined frontmatter.</returns>
	public static string CombineFrontmatter(string input) =>
		CombineFrontmatter(input, FrontmatterNaming.Standard, FrontmatterOrder.Sorted, FrontmatterMergeStrategy.Conservative);

	/// <summary>
	/// Combines multiple frontmatter sections in a markdown document into a single frontmatter section.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <param name="propertyNamingMode">The naming mode for frontmatter properties.</param>
	/// <returns>A string containing the markdown document with combined frontmatter.</returns>
	public static string CombineFrontmatter(string input, FrontmatterNaming propertyNamingMode) =>
		CombineFrontmatter(input, propertyNamingMode, FrontmatterOrder.Sorted, FrontmatterMergeStrategy.Conservative);

	/// <summary>
	/// Combines multiple frontmatter sections in a markdown document into a single frontmatter section.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <param name="propertyNamingMode">The naming mode for frontmatter properties.</param>
	/// <param name="orderMode">The ordering mode for frontmatter properties.</param>
	/// <returns>A string containing the markdown document with combined frontmatter.</returns>
	public static string CombineFrontmatter(string input, FrontmatterNaming propertyNamingMode, FrontmatterOrder orderMode) =>
		CombineFrontmatter(input, propertyNamingMode, orderMode, FrontmatterMergeStrategy.Conservative);

	/// <summary>
	/// Combines multiple frontmatter sections in a markdown document into a single frontmatter section.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <param name="propertyNamingMode">The naming mode for frontmatter properties.</param>
	/// <param name="orderMode">The ordering mode for frontmatter properties.</param>
	/// <param name="mergeStrategy">The strategy for merging similar properties.</param>
	/// <returns>A string containing the markdown document with combined frontmatter.</returns>
	/// <exception cref="ArgumentNullException">Thrown when input is null.</exception>
	public static string CombineFrontmatter(string input, FrontmatterNaming propertyNamingMode, FrontmatterOrder orderMode, FrontmatterMergeStrategy mergeStrategy)
	{
		Ensure.NotNull(input);

		// Generate a unique cache key based on the content and options
		uint optionsHash = (uint)propertyNamingMode | ((uint)orderMode << 8) | ((uint)mergeStrategy << 16);
		(string Content, uint Options) cacheKey = (input, optionsHash);

		// Try to get from cache first
		if (ProcessedFrontmatterCache.TryGetValue(cacheKey, out string? cachedResult))
		{
			return cachedResult;
		}

		List<Dictionary<string, object>> frontmatterObjects = ExtractFrontmatterObjects(input, out string body, out bool hasUnreadableBlock);

		// A block that could not be parsed would be dropped from the rebuilt header while the body still
		// starts after it, so the document is left alone rather than losing that block's text. A tag such as
		// R Markdown's !r is not in the values read, so a rebuilt header would lose it the same way.
		if (frontmatterObjects.Count == 0 || hasUnreadableBlock || HeaderHoldsDroppedTag(input))
		{
			// Cache the original content since no processing was needed
			ProcessedFrontmatterCache.Add(cacheKey, input);
			return input;
		}

		Dictionary<string, object> combinedFrontmatterObject = CombineAllFrontmatterObjects(frontmatterObjects);
		Dictionary<string, object> documentValues = new(combinedFrontmatterObject);

		// Apply property merging if enabled
		if (mergeStrategy != FrontmatterMergeStrategy.None)
		{
			combinedFrontmatterObject = PropertyMerger.MergeSimilarProperties(combinedFrontmatterObject, mergeStrategy);
		}

		// Standardize property names using fuzzy matching if enabled
		if (propertyNamingMode == FrontmatterNaming.Standard)
		{
			combinedFrontmatterObject = NameStandardizer.StandardizePropertyNames(combinedFrontmatterObject);
		}

		// Sort properties according to standard conventions if enabled
		if (orderMode == FrontmatterOrder.Sorted)
		{
			combinedFrontmatterObject = SortFrontmatterProperties(combinedFrontmatterObject);
		}

		string nl = NewLineOf(input);
		string combinedFrontmatter = WithNewLines(YamlSerializer.SerializeDocumentValues(combinedFrontmatterObject, documentValues, FindQuotedDocumentStrings(input), FindQuotedNestedDocumentStrings(input), FindPlainDocumentKeys(input)).Trim(), nl);

		string result = $"{FrontmatterDelimiter}{nl}{combinedFrontmatter}{nl}{FrontmatterDelimiter}{nl}{body}";

		// Cache the processed result
		ProcessedFrontmatterCache.Add(cacheKey, result);

		return result;
	}

	/// <summary>
	/// Extracts frontmatter from a markdown document.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <remarks>
	/// Consecutive frontmatter blocks form one header, so their properties are combined, and the first
	/// block to define a key wins.
	/// </remarks>
	/// <returns>A dictionary containing the frontmatter properties, or null if no frontmatter is found.</returns>
	/// <exception cref="ArgumentNullException">Thrown when input is null.</exception>
	public static Dictionary<string, object>? ExtractFrontmatter(string input)
	{
		Ensure.NotNull(input);

		if (!HasFrontmatter(input))
		{
			return null;
		}

		// Stacked blocks are one header, as AddFrontmatter and ExtractBody treat them, so fold them all
		// and let an earlier block win a repeated key.
		Dictionary<string, object> frontmatter = CombineAllFrontmatterObjects(ExtractFrontmatterObjects(input, out _));
		return frontmatter.Count > 0 ? frontmatter : null;
	}

	/// <summary>
	/// Checks if a markdown document contains frontmatter.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <remarks>
	/// Only a closed block counts. A document that opens with a <c>---</c> line that never closes, such as
	/// a markdown thematic break, has no frontmatter, so <see cref="AddFrontmatter"/> writes a header in front
	/// of it instead of leaving it alone.
	/// </remarks>
	/// <returns>True if the document contains frontmatter, false otherwise.</returns>
	/// <exception cref="ArgumentNullException">Thrown when input is null.</exception>
	public static bool HasFrontmatter(string input)
	{
		Ensure.NotNull(input);

		return TrySplitFrontmatterBlocks(input, out _, out _);
	}

	/// <summary>
	/// Checks whether the first line of a document is a frontmatter delimiter, whether or not a closing
	/// delimiter follows it.
	/// </summary>
	/// <param name="input">The document to inspect.</param>
	/// <returns>True if the document's first line is a delimiter, false otherwise.</returns>
	private static bool OpensWithDelimiter(string input)
	{
		// The opening delimiter follows the same rule as the closing one, so trailing whitespace an editor
		// left behind does not hide the header. A leading byte order mark is skipped, since callers that
		// decode bytes or streams themselves keep it where File.ReadAllText would strip it.
		int start = OpeningLineStart(input);
		int end = input.IndexOfAny(['\r', '\n'], start);
		return end >= 0 && IsDelimiterLine(input[start..end]);
	}

	/// <summary>
	/// Finds where the first line of a document starts, skipping a leading byte order mark.
	/// </summary>
	/// <param name="input">The document to inspect.</param>
	/// <returns>The offset of the first character after any byte order mark.</returns>
	private static int OpeningLineStart(string input) => input.Length > 0 && input[0] == ByteOrderMark ? 1 : 0;

	/// <summary>
	/// Adds frontmatter to a markdown document that doesn't already have it.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <param name="frontmatter">The frontmatter properties to add.</param>
	/// <returns>A string containing the markdown document with added frontmatter.</returns>
	/// <exception cref="ArgumentNullException">Thrown when input is null.</exception>
	/// <exception cref="ArgumentException">Thrown when a frontmatter value contains itself.</exception>
	public static string AddFrontmatter(string input, Dictionary<string, object> frontmatter)
	{
		Ensure.NotNull(input);

		if (frontmatter == null || frontmatter.Count == 0)
		{
			return input;
		}

		if (HasFrontmatter(input))
		{
			// Every existing block is folded in, since ReplaceFrontmatter keeps only the body after all of them.
			List<Dictionary<string, object>> existing = ExtractFrontmatterObjects(input, out _, out bool hasUnreadableBlock);

			// Frontmatter that is present but could not be read is left alone rather than overwritten, so a
			// gap in parsing loses nothing. Only a genuinely empty block is treated as having no properties.
			if (hasUnreadableBlock)
			{
				return input;
			}

			Dictionary<string, object> existingProperties = CombineAllFrontmatterObjects(existing);
			Dictionary<string, object> combined = CombineFrontmatterObjects(existingProperties, frontmatter);

			// Adding keys to a single header does not need the header rebuilt, which would drop its comments
			// and rewrite its formatting, so the new keys are written in front of its closing delimiter.
			if (TryInsertIntoHeader(input, existingProperties, frontmatter, out string? inserted))
			{
				return inserted;
			}

			return ReplaceFrontmatter(input, combined);
		}

		string nl = NewLineOf(input);
		string yamlFrontmatter = WithNewLines(YamlSerializer.SerializeCallerValues(frontmatter).Trim(), nl);
		return WithHeader(yamlFrontmatter, input, nl);
	}

	/// <summary>
	/// Adds properties to a document's header by inserting them in front of its closing delimiter, leaving
	/// the rest of the header, its comments and formatting included, exactly as written.
	/// </summary>
	/// <remarks>
	/// Only a document with a single frontmatter block that already holds properties qualifies: stacked
	/// blocks have to be folded into one, and an empty placeholder header is replaced. Keys the header already has are left out, as <see cref="CombineFrontmatterObjects"/> keeps
	/// the existing value, so when the header already has every key nothing is inserted and it is kept as written. The body is written as a rebuilt header would write it. The result is read back,
	/// and it is used only when it holds exactly the existing properties plus the added ones, as the reader reads
	/// their written text back, and the original body; anything
	/// else, such as a header written as a flow mapping, falls back to rebuilding the header.
	/// </remarks>
	/// <param name="input">The document, which has frontmatter that could be read.</param>
	/// <param name="existing">The properties the document's header already holds.</param>
	/// <param name="frontmatter">The properties to add.</param>
	/// <param name="result">The document with the new properties inserted, when this returns true.</param>
	/// <returns>True if the properties could be inserted into the header as written, false otherwise.</returns>
	private static bool TryInsertIntoHeader(
		string input,
		Dictionary<string, object> existing,
		Dictionary<string, object> frontmatter,
		[NotNullWhen(true)] out string? result)
	{
		result = null;

		Dictionary<string, object> added = frontmatter
			.Where(property => !existing.ContainsKey(property.Key))
			.ToDictionary(property => property.Key, property => property.Value);

		if (existing.Count == 0
			|| !TrySplitFrontmatterBlocks(input, out List<string> blocks, out string body)
			|| blocks.Count != 1)
		{
			return false;
		}

		// The first closing delimiter after the opening line ends the single block.
		List<(int Start, int End)> lines = SplitLines(input);
		int close = 1;
		while (close < lines.Count && !IsClosingDelimiterLine(input[lines[close].Start..lines[close].End]))
		{
			close++;
		}

		if (close == lines.Count)
		{
			return false;
		}

		string nl = NewLineOf(input);
		string addedText = added.Count == 0 ? string.Empty : YamlSerializer.SerializeCallerValues(added).Trim();
		string addedYaml = added.Count == 0 ? string.Empty : WithNewLines(addedText, nl) + nl;

		// The header is read back by the same reader as the candidate, so the expected properties are built from
		// the added keys as that reader sees their written text rather than from the caller's objects: a double
		// that isn't exact in float32 or a decimal with a trailing zero reads back differently from the value the
		// caller passed, and comparing against the raw value would reject every such insert.
		Dictionary<string, object> expected = new(existing);
		if (added.Count > 0)
		{
			if (!YamlSerializer.TryParseYamlObject(addedText, out Dictionary<string, object>? addedParsed))
			{
				return false;
			}

			foreach (KeyValuePair<string, object> property in addedParsed)
			{
				expected[property.Key] = property.Value;
			}
		}
		int at = lines[close].Start;
		string closingLine = input[at..lines[close].End].TrimEnd();

		// The opening line is written as a bare delimiter, as a rebuilt header's is, so a byte order mark or
		// trailing whitespace on it is dropped.
		string header = FrontmatterDelimiter + nl + input[lines[1].Start..at] + addedYaml + closingLine + nl;
		string candidate = JoinHeaderAndBody(header, body, nl);

		if (!TrySplitFrontmatterBlocks(candidate, out List<string> candidateBlocks, out string candidateBody)
			|| candidateBlocks.Count != 1
			|| TrimBody(candidateBody) != TrimBody(body)
			|| !YamlSerializer.TryParseYamlObject(candidateBlocks[0].Trim(), out Dictionary<string, object>? parsed)
			|| YamlSerializer.SerializeYamlObject(parsed) != YamlSerializer.SerializeYamlObject(expected))
		{
			return false;
		}

		result = candidate;
		return true;
	}

	/// <summary>
	/// Replaces existing frontmatter in a markdown document with new frontmatter.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <param name="frontmatter">The new frontmatter properties.</param>
	/// <returns>
	/// A string containing the markdown document with replaced frontmatter. When the existing header holds a
	/// tag that reading drops, such as R Markdown's <c>!r</c>, the document is returned unchanged rather than
	/// losing the tag; removing the header first replaces it regardless.
	/// </returns>
	/// <exception cref="ArgumentNullException">Thrown when input is null.</exception>
	/// <exception cref="ArgumentException">Thrown when a frontmatter value contains itself.</exception>
	public static string ReplaceFrontmatter(string input, Dictionary<string, object> frontmatter)
	{
		Ensure.NotNull(input);

		if (frontmatter == null || frontmatter.Count == 0)
		{
			return RemoveFrontmatter(input);
		}

		// A tag such as R Markdown's !r is not in the values read from the header, so rewriting the header
		// would silently drop it. The document is left alone instead.
		if (HeaderHoldsDroppedTag(input))
		{
			return input;
		}

		// Values the existing header already holds are written as read from the document, so only the
		// values the caller changed or added get the YAML 1.1 quoting caller values need.
		Dictionary<string, object> existing = CombineAllFrontmatterObjects(ExtractFrontmatterObjects(input, out string body));
		string nl = NewLineOf(input);
		string yamlFrontmatter = WithNewLines(YamlSerializer.SerializeValuesForDocument(frontmatter, existing, FindQuotedDocumentStrings(input), FindPlainDocumentScalars(input), FindQuotedNestedDocumentStrings(input), FindPlainDocumentKeys(input)).Trim(), nl);
		return WithHeader(yamlFrontmatter, body, nl);
	}

	/// <summary>
	/// Removes frontmatter from a markdown document.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <returns>A string containing the markdown document with frontmatter removed.</returns>
	/// <exception cref="ArgumentNullException">Thrown when input is null.</exception>
	public static string RemoveFrontmatter(string input)
	{
		Ensure.NotNull(input);

		if (!HasFrontmatter(input))
		{
			return input;
		}

		ExtractFrontmatterObjects(input, out string body);
		string nl = NewLineOf(input);
		string section = BodySection(body, nl);

		// A body that opens with a --- … --- passage would read back as a header once it is the first
		// line, so it keeps one blank line ahead of it, as it does when written under a header.
		return HasFrontmatter(section) ? nl + section : section;
	}

	/// <summary>
	/// Extracts the document body (content after frontmatter) from a markdown document.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <returns>A string containing only the document body without frontmatter.</returns>
	/// <exception cref="ArgumentNullException">Thrown when input is null.</exception>
	public static string ExtractBody(string input)
	{
		Ensure.NotNull(input);

		ExtractFrontmatterObjects(input, out string body);
		return TrimBody(body);
	}

	/// <summary>
	/// Serializes a dictionary to YAML frontmatter format.
	/// </summary>
	/// <param name="frontmatter">The frontmatter dictionary to serialize.</param>
	/// <returns>A string containing the serialized YAML frontmatter.</returns>
	/// <exception cref="ArgumentException">Thrown when a frontmatter value contains itself.</exception>
	public static string SerializeFrontmatter(Dictionary<string, object> frontmatter) => frontmatter == null || frontmatter.Count == 0 ? string.Empty : YamlSerializer.SerializeCallerValues(frontmatter).Trim();

	/// <summary>
	/// Sorts frontmatter properties according to standard conventions.
	/// </summary>
	/// <param name="frontmatter">The frontmatter dictionary to sort.</param>
	/// <returns>A new dictionary with properties in the standard order.</returns>
	private static Dictionary<string, object> SortFrontmatterProperties(Dictionary<string, object> frontmatter)
	{
		// Create a new dictionary to hold the sorted properties
		Dictionary<string, object> sortedFrontmatter = [];

		// First add properties in the standard order (if they exist)
		foreach (string key in StandardOrder.PropertyNames)
		{
			if (frontmatter.TryGetValue(key, out object? value))
			{
				sortedFrontmatter[key] = value;
			}
		}

		// Then add any remaining properties that weren't in the standard order
		foreach (KeyValuePair<string, object> property in frontmatter)
		{
			if (!sortedFrontmatter.ContainsKey(property.Key))
			{
				sortedFrontmatter[property.Key] = property.Value;
			}
		}

		return sortedFrontmatter;
	}

	/// <summary>
	/// Extracts all frontmatter objects from a markdown document.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <param name="body">Output parameter that will contain the markdown body without frontmatter.</param>
	/// <returns>A collection of dictionaries representing each frontmatter section.</returns>
	/// <exception cref="InvalidOperationException">Thrown when there are too many frontmatter sections in the document.</exception>
	private static List<Dictionary<string, object>> ExtractFrontmatterObjects(string input, out string body) =>
		ExtractFrontmatterObjects(input, out body, out _);

	/// <summary>
	/// Extracts all frontmatter objects from a markdown document, reporting whether any of it could not be read.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <param name="body">Output parameter that will contain the markdown body without frontmatter.</param>
	/// <param name="hasUnreadableBlock">
	/// True when a non-blank frontmatter block failed to parse. Such text is missing from the returned objects
	/// but not from the document. A block that parses but holds no keys (a comment only, <c>~</c>, <c>null</c>
	/// or <c>{}</c>) is empty, not unreadable, so it is skipped without being reported. An opening delimiter
	/// that never closes is not frontmatter, so it is not reported here either.
	/// </param>
	/// <returns>A collection of dictionaries representing each frontmatter section that parsed.</returns>
	private static List<Dictionary<string, object>> ExtractFrontmatterObjects(string input, out string body, out bool hasUnreadableBlock)
	{
		List<Dictionary<string, object>> frontmatterObjects = [];
		hasUnreadableBlock = false;

		if (!TrySplitFrontmatterBlocks(input, out List<string> blocks, out body))
		{
			return frontmatterObjects;
		}

		foreach (string block in blocks)
		{
			string section = block.Trim();
			if (string.IsNullOrWhiteSpace(section))
			{
				continue;
			}

			if (YamlSerializer.TryParseYamlObject(section, out Dictionary<string, object>? frontmatterObject) && frontmatterObject != null)
			{
				frontmatterObjects.Add(frontmatterObject);
			}
			else if (!YamlSerializer.IsEmptyYamlDocument(section))
			{
				hasUnreadableBlock = true;
			}
		}

		return frontmatterObjects;
	}

	/// <summary>
	/// Finds the strings a document's frontmatter writes as quoted scalars, by key, so a rewritten header can
	/// keep them quoted. A repeated key takes its quoting from the earliest block that holds it, the block whose
	/// value <see cref="CombineAllFrontmatterObjects"/> keeps.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <returns>The quoted string values, by key; empty when the document has no frontmatter.</returns>
	private static Dictionary<string, string> FindQuotedDocumentStrings(string input)
	{
		Dictionary<string, string> quoted = new(StringComparer.Ordinal);
		if (!TrySplitFrontmatterBlocks(input, out List<string> blocks, out _))
		{
			return quoted;
		}

		HashSet<string> seen = new(StringComparer.Ordinal);
		foreach (string section in blocks.Select(block => block.Trim()))
		{
			if (string.IsNullOrWhiteSpace(section)
				|| !YamlSerializer.TryParseYamlObject(section, out Dictionary<string, object>? properties))
			{
				continue;
			}

			Dictionary<string, string> blockQuoted = YamlSerializer.FindQuotedTopLevelStrings(section);
			foreach (string key in properties.Keys)
			{
				if (seen.Add(key) && blockQuoted.TryGetValue(key, out string? text))
				{
					quoted[key] = text;
				}
			}
		}

		return quoted;
	}

	/// <summary>
	/// Finds the nested scalars a document's frontmatter writes plain, by top-level key, so a rewritten header
	/// can keep them plain inside a mapping or list the caller changed. A repeated key takes them from the
	/// earliest block that holds it, the block whose value <see cref="CombineAllFrontmatterObjects"/> keeps.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <returns>The paths of the plain nested scalars, by top-level key; empty when the document has no frontmatter.</returns>
	private static Dictionary<string, HashSet<string>> FindPlainDocumentScalars(string input) =>
		FindNestedDocumentScalars(input, YamlSerializer.FindPlainNestedScalars);

	/// <summary>
	/// Finds the nested strings a document's frontmatter writes quoted, by top-level key, so a rewritten header
	/// can keep them quoted inside a mapping or list the caller left unchanged (#263). A repeated key takes them
	/// from the earliest block that holds it, the block whose value <see cref="CombineAllFrontmatterObjects"/> keeps.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <returns>The paths of the quoted nested strings, by top-level key; empty when the document has no frontmatter.</returns>
	private static Dictionary<string, HashSet<string>> FindQuotedNestedDocumentStrings(string input) =>
		FindNestedDocumentScalars(input, YamlSerializer.FindQuotedNestedStrings);

	/// <summary>
	/// Finds the mapping keys a document's frontmatter writes plain, by top-level key, so a rewritten header can
	/// keep them plain (#251). A repeated key takes them from the earliest block that holds it, the block whose
	/// value <see cref="CombineAllFrontmatterObjects"/> keeps.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <returns>The plain keys, by top-level key; empty when the document has no frontmatter.</returns>
	private static Dictionary<string, HashSet<string>> FindPlainDocumentKeys(string input) =>
		FindNestedDocumentScalars(input, YamlSerializer.FindPlainKeys);

	/// <summary>
	/// Finds the nested scalars of a document's frontmatter that one block's finder selects, by top-level key. A
	/// repeated key takes them from the earliest block that holds it.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <param name="findInBlock">Finds the selected nested scalars of one block, by top-level key.</param>
	/// <returns>The paths of the selected nested scalars, by top-level key; empty when the document has no frontmatter.</returns>
	private static Dictionary<string, HashSet<string>> FindNestedDocumentScalars(string input, Func<string, Dictionary<string, HashSet<string>>> findInBlock)
	{
		Dictionary<string, HashSet<string>> plain = new(StringComparer.Ordinal);
		if (!TrySplitFrontmatterBlocks(input, out List<string> blocks, out _))
		{
			return plain;
		}

		HashSet<string> seen = new(StringComparer.Ordinal);
		foreach (string section in blocks.Select(block => block.Trim()))
		{
			if (string.IsNullOrWhiteSpace(section)
				|| !YamlSerializer.TryParseYamlObject(section, out Dictionary<string, object>? properties))
			{
				continue;
			}

			Dictionary<string, HashSet<string>> blockPlain = findInBlock(section);
			foreach (string key in properties.Keys)
			{
				if (seen.Add(key) && blockPlain.TryGetValue(key, out HashSet<string>? paths))
				{
					plain[key] = paths;
				}
			}
		}

		return plain;
	}

	/// <summary>
	/// Reports whether any of a document's frontmatter blocks holds a tag that reading drops, such as
	/// R Markdown's <c>!r</c>, so a rebuilt header would lose it.
	/// </summary>
	/// <param name="input">The markdown document content as a string.</param>
	/// <returns>true if a frontmatter block holds a tag that reading drops; otherwise, false.</returns>
	private static bool HeaderHoldsDroppedTag(string input) =>
		TrySplitFrontmatterBlocks(input, out List<string> blocks, out _)
		&& blocks.Any(block => YamlSerializer.HoldsDroppedTag(block.Trim()));

	/// <summary>
	/// Folds frontmatter objects into one, in document order, so an earlier block wins a repeated key.
	/// </summary>
	/// <param name="frontmatterObjects">The frontmatter objects to fold.</param>
	/// <returns>The combined frontmatter, empty when there are no objects.</returns>
	private static Dictionary<string, object> CombineAllFrontmatterObjects(List<Dictionary<string, object>> frontmatterObjects)
	{
		Dictionary<string, object> combined = [];
		foreach (Dictionary<string, object> frontmatterObject in frontmatterObjects)
		{
			combined = CombineFrontmatterObjects(combined, frontmatterObject);
		}

		return combined;
	}

	/// <summary>
	/// Splits the frontmatter blocks at the top of a document from its body.
	/// </summary>
	/// <remarks>
	/// Delimiters are recognised only as whole lines, so a <c>---</c> inside a value or a markdown
	/// horizontal rule in the body is never mistaken for one. The first line opens a block, which closes
	/// at the next delimiter line, including one at the very end of the document. YAML's document end
	/// marker <c>...</c>, which Pandoc metadata blocks use, also closes a block but never opens one; a
	/// rewritten document always closes its frontmatter with <c>---</c>. Further blocks are
	/// consumed only while each opens on the line straight after the previous one closed and holds
	/// frontmatter rather than body text (see <see cref="IsFollowOnBlock"/>); the body is everything after
	/// the last block consumed.
	/// </remarks>
	/// <param name="input">The markdown document content as a string.</param>
	/// <param name="blocks">The raw text of each frontmatter block, in document order.</param>
	/// <param name="body">The document after the last frontmatter block, or the whole input when there is none.</param>
	/// <returns>True if at least one closed frontmatter block was found, false otherwise.</returns>
	private static bool TrySplitFrontmatterBlocks(string input, out List<string> blocks, out string body)
	{
		blocks = [];
		body = input;

		if (!OpensWithDelimiter(input))
		{
			return false;
		}

		List<(int Start, int End)> lines = SplitLines(input);
		lines[0] = (OpeningLineStart(input), lines[0].End);
		bool IsDelimiterAt(int index) => IsDelimiterLine(input[lines[index].Start..lines[index].End]);
		bool IsCloserAt(int index) => IsClosingDelimiterLine(input[lines[index].Start..lines[index].End]);

		int next = 0;
		while (next < lines.Count && IsDelimiterAt(next))
		{
			int close = next + 1;
			while (close < lines.Count && !IsCloserAt(close))
			{
				close++;
			}

			if (close == lines.Count)
			{
				break;
			}

			string block = close == next + 1
				? string.Empty
				: input[lines[next + 1].Start..lines[close - 1].End];

			// A thematic break placed directly under the header looks like the start of another block.
			// Only the first block is taken on trust; a later one must look like frontmatter, or it and
			// everything after it stay in the body.
			if (blocks.Count > 0 && !IsFollowOnBlock(block, lines, next, close, input))
			{
				break;
			}

			blocks.Add(block);
			next = close + 1;
		}

		if (blocks.Count == 0)
		{
			return false;
		}

		body = next < lines.Count ? input[lines[next].Start..] : string.Empty;
		return true;
	}

	/// <summary>
	/// Checks whether a block that follows the first one is really frontmatter rather than body text
	/// set between two thematic breaks.
	/// </summary>
	/// <remarks>
	/// A follow-on block has to hold a non-empty YAML mapping, and it may not open or close with a blank
	/// line. Stacked headers are written tight against their delimiters, whereas markdown around a
	/// thematic break is usually spaced out from it, so a blank line marks the block as body text even
	/// when that text happens to parse as YAML.
	/// </remarks>
	/// <param name="block">The raw text between the block's delimiters.</param>
	/// <param name="lines">The lines of the document.</param>
	/// <param name="open">The index of the block's opening delimiter line.</param>
	/// <param name="close">The index of the block's closing delimiter line.</param>
	/// <param name="input">The document.</param>
	/// <returns>True if the block should be read as frontmatter, false if it belongs to the body.</returns>
	private static bool IsFollowOnBlock(string block, List<(int Start, int End)> lines, int open, int close, string input)
	{
		bool IsBlankAt(int index) => string.IsNullOrWhiteSpace(input[lines[index].Start..lines[index].End]);

		return close > open + 1
			&& !IsBlankAt(open + 1)
			&& !IsBlankAt(close - 1)
			&& YamlSerializer.TryParseYamlObject(block.Trim(), out Dictionary<string, object>? properties)
			&& properties.Count > 0;
	}

	/// <summary>
	/// Finds the lines of a document, recognising CRLF, LF and CR endings wherever they occur.
	/// </summary>
	/// <param name="input">The document to split.</param>
	/// <returns>The start and end offset of each line, excluding its line ending.</returns>
	private static List<(int Start, int End)> SplitLines(string input)
	{
		List<(int Start, int End)> lines = [];
		int start = 0;

		for (int i = 0; i < input.Length; i++)
		{
			char c = input[i];
			if (c is not '\r' and not '\n')
			{
				continue;
			}

			lines.Add((start, i));
			if (c == '\r' && i + 1 < input.Length && input[i + 1] == '\n')
			{
				i++;
			}

			start = i + 1;
		}

		lines.Add((start, input.Length));
		return lines;
	}

	/// <summary>
	/// Trims a document body for output, dropping the blank lines before its first content line and the
	/// whitespace after its last. Unlike <see cref="string.Trim()"/>, it keeps the first content line's
	/// indentation, so a body that opens with an indented code block or nested list content survives.
	/// A leading byte order mark is dropped too: it is not whitespace, so it would otherwise be carried
	/// past a newly written header and hide the first line from markdown renderers.
	/// </summary>
	/// <param name="body">The body to trim.</param>
	/// <returns>The body without a byte order mark, leading blank lines or trailing whitespace.</returns>
	private static string TrimBody(string body)
	{
		int start = OpeningLineStart(body);
		for (int i = start; i < body.Length; i++)
		{
			char c = body[i];
			if (c is '\n' or '\r')
			{
				start = i + 1;
			}
			else if (!char.IsWhiteSpace(c))
			{
				break;
			}
		}

		return body[start..].TrimEnd();
	}

	/// <summary>
	/// Formats a document body for output after a header: the trimmed body followed by a line ending, or
	/// nothing at all when the body is empty, so a header-only document does not gain a blank line.
	/// </summary>
	/// <param name="body">The body to format.</param>
	/// <param name="newLine">The line ending to end the body with.</param>
	/// <returns>The trimmed body and its line ending, or an empty string.</returns>
	private static string BodySection(string body, string newLine)
	{
		string trimmed = TrimBody(body);
		return trimmed.Length == 0 ? string.Empty : trimmed + newLine;
	}

	/// <summary>
	/// Writes a document from serialized header properties and a body.
	/// </summary>
	/// <param name="yamlFrontmatter">The serialized header properties.</param>
	/// <param name="body">The body to write after the header.</param>
	/// <param name="newLine">The line ending to use.</param>
	/// <returns>The document.</returns>
	private static string WithHeader(string yamlFrontmatter, string body, string newLine) =>
		JoinHeaderAndBody($"{FrontmatterDelimiter}{newLine}{yamlFrontmatter}{newLine}{FrontmatterDelimiter}{newLine}", body, newLine);

	/// <summary>
	/// Writes a document from a complete header, delimiters included, and a body.
	/// </summary>
	/// <remarks>
	/// The body is written directly under the header unless that would make a passage at its top read back
	/// as another frontmatter block, as a <c>---</c> … <c>---</c> passage holding <c>key: value</c> text
	/// would. Such a body keeps one blank line ahead of it, which is what set it apart in the first place.
	/// </remarks>
	/// <param name="header">The header, ending with its closing delimiter and a line ending.</param>
	/// <param name="body">The body to write after the header.</param>
	/// <param name="newLine">The line ending to use.</param>
	/// <returns>The document.</returns>
	private static string JoinHeaderAndBody(string header, string body, string newLine)
	{
		string section = BodySection(body, newLine);
		string document = header + section;

		return TrySplitFrontmatterBlocks(document, out List<string> blocks, out _) && blocks.Count > 1
			? header + newLine + section
			: document;
	}

	/// <summary>
	/// Checks whether a line is a frontmatter delimiter, allowing trailing whitespace.
	/// </summary>
	/// <param name="line">The line to check, without its line ending.</param>
	/// <returns>True if the line is a frontmatter delimiter, false otherwise.</returns>
	private static bool IsDelimiterLine(string line) => line.TrimEnd() == FrontmatterDelimiter;

	/// <summary>
	/// Checks whether a line can close a frontmatter block: a delimiter, or YAML's document end marker
	/// <c>...</c>, either allowing trailing whitespace.
	/// </summary>
	/// <param name="line">The line to check, without its line ending.</param>
	/// <returns>True if the line closes a frontmatter block, false otherwise.</returns>
	private static bool IsClosingDelimiterLine(string line) =>
		IsDelimiterLine(line) || line.TrimEnd() == DocumentEndMarker;

	/// <summary>
	/// Finds the line ending a document uses, so a rewritten document keeps it rather than mixing in the
	/// host's.
	/// </summary>
	/// <param name="input">The document to inspect.</param>
	/// <returns>
	/// The document's first line ending, CRLF, LF or CR, or <see cref="Environment.NewLine"/> when it has none.
	/// </returns>
	private static string NewLineOf(string input)
	{
		int index = input.IndexOfAny(['\r', '\n']);
		if (index < 0)
		{
			return Environment.NewLine;
		}

		if (input[index] == '\n')
		{
			return "\n";
		}

		return index + 1 < input.Length && input[index + 1] == '\n' ? "\r\n" : "\r";
	}

	/// <summary>
	/// Rewrites every line ending in a piece of text to the given one.
	/// </summary>
	/// <param name="text">The text to rewrite, such as serialized YAML.</param>
	/// <param name="newLine">The line ending to use.</param>
	/// <returns>The text with only <paramref name="newLine"/> line endings.</returns>
	private static string WithNewLines(string text, string newLine)
	{
		List<(int Start, int End)> lines = SplitLines(text);
		StringBuilder builder = new(text.Length);
		for (int i = 0; i < lines.Count; i++)
		{
			if (i > 0)
			{
				builder.Append(newLine);
			}

			builder.Append(text, lines[i].Start, lines[i].End - lines[i].Start);
		}

		return builder.ToString();
	}

	/// <summary>
	/// Combines two frontmatter dictionaries into a single dictionary.
	/// </summary>
	/// <param name="a">The first frontmatter dictionary.</param>
	/// <param name="b">The second frontmatter dictionary.</param>
	/// <returns>A new dictionary containing the combined frontmatter.</returns>
	/// <exception cref="InvalidOperationException">Thrown when there is a conflict between frontmatter values.</exception>
	private static Dictionary<string, object> CombineFrontmatterObjects(IDictionary<string, object> a, IDictionary<string, object> b)
	{
		Dictionary<string, object> combinedFrontmatterObject = [];

		// First, add all properties from dictionary a
		foreach (KeyValuePair<string, object> kvp in a)
		{
			combinedFrontmatterObject[kvp.Key] = kvp.Value;
		}

		// Then, add properties from dictionary b that don't exist in a
		foreach (KeyValuePair<string, object> kvp in b)
		{
			if (!combinedFrontmatterObject.ContainsKey(kvp.Key))
			{
				combinedFrontmatterObject[kvp.Key] = kvp.Value;
			}
		}

		return combinedFrontmatterObject;
	}
}
