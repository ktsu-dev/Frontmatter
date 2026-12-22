// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Frontmatter;

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.EventEmitters;
using YamlDotNet.Serialization.NamingConventions;

/// <summary>
/// Provides utilities for parsing and serializing YAML content.
/// </summary>
public static class YamlSerializer
{
	/// <summary>
	/// Cache for parsed YAML to avoid repeated parsing.
	/// Keyed by the YAML text itself, compared ordinally, so a cache hit means the input really is
	/// identical rather than merely hashing alike. It is bounded so a long-running host does not keep every
	/// block it has parsed.
	/// </summary>
	internal static readonly BoundedCache<string, Dictionary<string, object>> ParsedYamlCache = new(capacity: 1024, StringComparer.Ordinal);

	/// <summary>
	/// The most values one block may expand to once its aliases are resolved. Frontmatter is a few dozen
	/// values; the limit only stops nested aliases from expanding exponentially.
	/// </summary>
	internal const int MaxExpandedValues = 100_000;

	/// <summary>
	/// The YAML 1.1 merge key, which merges the keys of another mapping, or of a sequence of mappings, into
	/// the mapping it is written in.
	/// </summary>
	private const string MergeKey = "<<";

	/// <summary>
	/// Stands in for a quoted <c>"&lt;&lt;"</c> scalar while a block is deserialized. Only a plain <c>&lt;&lt;</c>
	/// is the merge key; a quoted one is an ordinary string, but the deserialized dictionary no longer records
	/// how a key was written. The two noncharacters keep the stand-in from matching any key a document holds.
	/// </summary>
	private const string QuotedMergeKey = "\uFDD0<<\uFDD1";

	/// <summary>
	/// Reusable deserializer instance
	/// </summary>
	private static readonly IDeserializer Deserializer = new DeserializerBuilder()
		.WithNamingConvention(NullNamingConvention.Instance)
		.IgnoreUnmatchedProperties()
		.WithAttemptingUnquotedStringTypeDeserialization()
		.Build();

	/// <summary>
	/// Reusable serializer instance
	/// </summary>
	private static readonly ISerializer Serializer = CreateSerializerBuilder()
		.WithQuotingNecessaryStrings()
		.Build();

	/// <summary>
	/// Serializer for values a caller supplies. It also quotes strings that YAML 1.1 reads as booleans or
	/// numbers, such as <c>no</c>, <c>on</c> or <c>12:30</c>, so Jekyll, PyYAML and other YAML 1.1 readers
	/// see them as strings too. Values read from a document are not written with it: a plain <c>yes</c> is
	/// read as the string "yes", and quoting it would change what a YAML 1.1 reader sees in the other direction.
	/// </summary>
	private static readonly ISerializer CallerValueSerializer = CreateSerializerBuilder()
		.WithQuotingNecessaryStrings(quoteYaml1_1Strings: true)
		.Build();

	/// <summary>
	/// Creates the builder both serializers start from, so an option that one of them needs, such as the
	/// invariant scalar converter, cannot be left off the other. Only string quoting differs between them.
	/// </summary>
	/// <remarks>
	/// Aliases are disabled, so an object the caller passes under two keys is written in full under each
	/// instead of as an anchor (<c>&amp;o0</c>) and an alias (<c>*o0</c>). A header is text people edit, and
	/// readers such as Ruby's <c>YAML.safe_load</c> refuse aliases.
	/// </remarks>
	/// <returns>A serializer builder with every option the two serializers share.</returns>
	private static SerializerBuilder CreateSerializerBuilder() => new SerializerBuilder()
		.DisableAliases()
		.WithNamingConvention(NullNamingConvention.Instance)
		.ConfigureDefaultValuesHandling(DefaultValuesHandling.Preserve)
		.WithEventEmitter(next => new EdgeWhitespaceQuotingEventEmitter(next))
		.WithTypeConverter(new InvariantScalarTypeConverter())
		.WithTypeConverter(new JsonValueTypeConverter())
		.WithTypeConverter(new DocumentScalarTypeConverter())
		.WithTypeConverter(new QuotedDocumentScalarTypeConverter());

	/// <summary>
	/// Attempts to parse a YAML string into a dictionary object.
	/// </summary>
	/// <param name="input">The YAML string to parse.</param>
	/// <param name="result">When this method returns, contains the deserialized dictionary if parsing succeeded, or null if parsing failed.</param>
	/// <returns>true if the YAML was successfully parsed; otherwise, false.</returns>
	public static bool TryParseYamlObject(string input, [NotNullWhen(true)] out Dictionary<string, object>? result)
	{
		result = null;

		if (string.IsNullOrWhiteSpace(input))
		{
			return false;
		}

		// Try to get from cache first
		if (ParsedYamlCache.TryGetValue(input, out Dictionary<string, object>? cachedResult))
		{
			// Create a deep copy of the cached dictionary to prevent mutations from affecting other copies
			result = [];
			foreach (KeyValuePair<string, object> pair in cachedResult)
			{
				result[pair.Key] = DeepCloneValue(pair.Value);
			}

			return true;
		}

		try
		{
			// Simple approach with direct deserializer
			// A document with no content (a comment only, ~ or null) deserializes to null
			Dictionary<object, object>? rawData = Deserializer.Deserialize<Dictionary<object, object>?>(new QuotedMergeKeyParser(new TagTolerantParser(new Parser(new StringReader(input)))));
			if (rawData is null)
			{
				return false;
			}

			result = [];
			ConversionState state = new();
			state.Ancestors.Add(rawData);

			// Convert dictionary keys to strings and preserve the first occurrence of duplicate keys
			foreach (KeyValuePair<object, object> pair in ResolveMergeKeys(rawData, state))
			{
				if (pair.Key != null)
				{
					string key = ScalarKey(pair.Key);
					// Only add the key if it doesn't already exist
					if (!result.ContainsKey(key))
					{
						// Convert the value to ensure proper type handling
						result[key] = ConvertValue(pair.Value, state);
					}
				}
			}

			// Cache the successfully parsed result
			if (result.Count > 0)
			{
				// Create a deep copy for caching to prevent the cached instance from being modified
				Dictionary<string, object> cacheResult = [];
				foreach (KeyValuePair<string, object> pair in result)
				{
					cacheResult[pair.Key] = DeepCloneValue(pair.Value);
				}

				ParsedYamlCache.Add(input, cacheResult);
				return true;
			}
		}
		catch (YamlException)
		{
			// Return false for any YAML parsing errors
			result = null;
		}
		catch (InvalidOperationException) // More specific exception for deserialization errors
		{
			// Return false for deserialization errors
			result = null;
		}
		catch (ArgumentException) // More specific exception for argument errors
		{
			// Return false for argument errors
			result = null;
		}

		return false;
	}

	/// <summary>
	/// Reports whether a YAML document parses but holds no keys: a comment only, <c>~</c>, <c>null</c> or <c>{}</c>.
	/// </summary>
	/// <remarks>
	/// <see cref="TryParseYamlObject"/> returns false for such a document as well as for one that fails to parse;
	/// this tells the two apart, so an empty header can be treated as empty rather than unreadable.
	/// </remarks>
	/// <param name="input">The YAML text.</param>
	/// <returns>true if the document parses to nothing or to an empty mapping; otherwise, false.</returns>
	internal static bool IsEmptyYamlDocument(string input)
	{
		try
		{
			object? value = Deserializer.Deserialize<object?>(new TagTolerantParser(new Parser(new StringReader(input))));
			return value is null or System.Collections.IDictionary { Count: 0 };
		}
		catch (Exception ex) when (ex is YamlException or InvalidOperationException or ArgumentException)
		{
			return false;
		}
	}

	/// <summary>
	/// Serializes a dictionary to a YAML string.
	/// </summary>
	/// <param name="input">The dictionary to serialize.</param>
	/// <returns>A string containing the serialized YAML.</returns>
	/// <exception cref="ArgumentException">Thrown when a value contains itself.</exception>
	public static string SerializeYamlObject(Dictionary<string, object> input) =>
		input == null || input.Count == 0 ? string.Empty : Serialize(Serializer, input);

	/// <summary>
	/// Serializes properties a caller supplied to a YAML string, quoting strings that a YAML 1.1 reader
	/// would take for a boolean or a number as well as those a YAML 1.2 reader would.
	/// </summary>
	/// <param name="input">The dictionary to serialize.</param>
	/// <returns>A string containing the serialized YAML.</returns>
	/// <exception cref="ArgumentException">Thrown when a value contains itself.</exception>
	internal static string SerializeCallerValues(Dictionary<string, object> input) =>
		input == null || input.Count == 0 ? string.Empty : Serialize(CallerValueSerializer, input);

	/// <summary>
	/// Serializes properties, reporting a value that contains itself as an <see cref="ArgumentException"/>
	/// naming its key. With aliases disabled such a value cannot be written, and YamlDotNet stops at its
	/// recursion limit instead.
	/// </summary>
	/// <param name="serializer">The serializer to write with.</param>
	/// <param name="input">The properties to serialize.</param>
	/// <param name="plainKeys">The keys the document wrote plain, by top-level key; see <see cref="Write"/>.</param>
	/// <returns>A string containing the serialized YAML.</returns>
	/// <exception cref="ArgumentException">Thrown when a value contains itself.</exception>
	private static string Serialize(ISerializer serializer, Dictionary<string, object> input, IReadOnlyDictionary<string, HashSet<string>>? plainKeys = null)
	{
		try
		{
			return Write(serializer, input, plainKeys);
		}
		catch (MaximumRecursionLevelReachedException ex)
		{
			string key = input.Keys.FirstOrDefault(k => !CanSerialize(serializer, k, input[k])) ?? string.Empty;
			throw new ArgumentException($"The value of frontmatter property '{key}' contains itself, so it cannot be written as YAML.", nameof(input), ex);
		}
	}

	/// <summary>
	/// Serializes a value, writing characters outside the Basic Multilingual Plane, such as emoji, as the
	/// characters themselves (#250).
	/// </summary>
	/// <remarks>
	/// YamlDotNet's emitter does not treat a surrogate pair as printable, so it double-quotes any string that
	/// holds one and writes the character as a <c>\UXXXXXXXX</c> escape. Every scalar is therefore written
	/// with each such character stood in for by printable BMP characters (see
	/// <see cref="SupplementaryCharacterEmitter"/>), which are turned back into the character once the text
	/// is written. YAML 1.2 counts U+10000 to U+10FFFF as printable, so the result is valid in any style.
	/// </remarks>
	/// <param name="serializer">The serializer to write with.</param>
	/// <param name="input">The value to serialize.</param>
	/// <param name="plainKeys">
	/// The keys the document wrote plain, by top-level key (see <see cref="FindPlainKeys"/>), which are written
	/// plain again; null to write every key the way the serializer chooses.
	/// </param>
	/// <returns>A string containing the serialized YAML.</returns>
	private static string Write(ISerializer serializer, object input, IReadOnlyDictionary<string, HashSet<string>>? plainKeys = null)
	{
		using StringWriter writer = new(CultureInfo.InvariantCulture);
		IEmitter emitter = new SupplementaryCharacterEmitter(new Emitter(writer));
		if (plainKeys != null && plainKeys.Count > 0)
		{
			emitter = new PlainDocumentKeyEmitter(emitter, plainKeys);
		}

		serializer.Serialize(emitter, input);
		return SupplementaryCharacterEmitter.Decode(writer.ToString());
	}

	/// <summary>
	/// Reports whether one property can be serialized without reaching the recursion limit.
	/// </summary>
	/// <param name="serializer">The serializer to write with.</param>
	/// <param name="key">The property name.</param>
	/// <param name="value">The property value.</param>
	/// <returns>true if the property serializes; otherwise, false.</returns>
	private static bool CanSerialize(ISerializer serializer, string key, object value)
	{
		try
		{
			Write(serializer, new Dictionary<string, object> { [key] = value });
			return true;
		}
		catch (MaximumRecursionLevelReachedException)
		{
			return false;
		}
	}

	/// <summary>
	/// Serializes properties for a document that already has a header, writing each value the header already
	/// holds unchanged the way a value read from a document is written, and every other value the way a
	/// caller-supplied value is written.
	/// </summary>
	/// <remarks>
	/// A value read from a document is not given YAML 1.1 quoting, so rewriting a header the caller only
	/// partly changed keeps <c>published: no</c> or <c>last_seen: 12:30</c> as written instead of turning
	/// them into strings. A value is treated as unchanged when it serializes exactly as the header's value
	/// for the same key does.
	/// </remarks>
	/// <param name="input">The dictionary to serialize.</param>
	/// <param name="documentValues">The properties the document's existing header holds.</param>
	/// <param name="quotedDocumentStrings">
	/// The strings the header wrote as quoted scalars, by key (see <see cref="FindQuotedTopLevelStrings"/>).
	/// Such a string is written the way a caller value is, even when unchanged, so a quoted <c>'no'</c> keeps
	/// its quotes instead of becoming a plain <c>no</c> that a YAML 1.1 reader takes for a boolean.
	/// </param>
	/// <param name="plainDocumentScalars">
	/// The paths of the nested scalars the header wrote plain, by top-level key (see
	/// <see cref="FindPlainNestedScalars"/>). When the caller changed a mapping or list the header holds, each
	/// string inside it that is still the header's value at the same path, and that the header wrote plain, is
	/// written plain again rather than given YAML 1.1 quoting, so editing <c>flags</c> keeps its untouched
	/// <c>draft: no</c> as written (#242).
	/// </param>
	/// <param name="quotedNestedStrings">
	/// The paths of the nested strings the header wrote quoted, by top-level key (see
	/// <see cref="FindQuotedNestedStrings"/>). When the caller left a mapping or list the header holds unchanged,
	/// each such string is written quoted again if YAML 1.1 would read it plain as something else, so an
	/// untouched <c>flags:</c> keeps its <c>draft: 'no'</c> a string for Jekyll and PyYAML (#263).
	/// </param>
	/// <param name="plainKeys">
	/// The keys the document wrote plain, by top-level key (see <see cref="FindPlainKeys"/>). Each is written plain
	/// again, so a plain <c>2024:</c> key stays an integer key for YAML readers rather than becoming <c>"2024":</c> (#251).
	/// </param>
	/// <returns>A string containing the serialized YAML.</returns>
	internal static string SerializeValuesForDocument(Dictionary<string, object> input, IReadOnlyDictionary<string, object> documentValues, IReadOnlyDictionary<string, string>? quotedDocumentStrings = null, IReadOnlyDictionary<string, HashSet<string>>? plainDocumentScalars = null, IReadOnlyDictionary<string, HashSet<string>>? quotedNestedStrings = null, IReadOnlyDictionary<string, HashSet<string>>? plainKeys = null)
	{
		if (input == null || input.Count == 0)
		{
			return string.Empty;
		}

		if (documentValues == null || documentValues.Count == 0)
		{
			return Serialize(CallerValueSerializer, input);
		}

		// Consecutive keys written by the same serializer are serialized together, keeping the caller's key order.
		System.Text.StringBuilder yaml = new();
		Dictionary<string, object> run = [];
		bool runIsFromDocument = false;
		foreach (KeyValuePair<string, object> property in input)
		{
			bool fromDocument = IsUnchangedDocumentValue(property.Key, property.Value, documentValues)
				&& !WasQuotedInDocument(property.Key, property.Value, documentValues, quotedDocumentStrings);
			if (run.Count > 0 && fromDocument != runIsFromDocument)
			{
				yaml.Append(Serialize(runIsFromDocument ? Serializer : CallerValueSerializer, run, plainKeys));
				run = [];
			}

			object value = property.Value;
			if (!fromDocument
				&& plainDocumentScalars != null
				&& plainDocumentScalars.TryGetValue(property.Key, out HashSet<string>? plainPaths)
				&& documentValues.TryGetValue(property.Key, out object? documentValue))
			{
				value = MarkDocumentScalars(value, documentValue, string.Empty, plainPaths)!;
			}
			else if (fromDocument)
			{
				value = MarkQuotedNestedStrings(property.Key, value, documentValues, quotedNestedStrings);
			}

			runIsFromDocument = fromDocument;
			run[property.Key] = value;
		}

		yaml.Append(Serialize(runIsFromDocument ? Serializer : CallerValueSerializer, run, plainKeys));
		return yaml.ToString();
	}

	/// <summary>
	/// Serializes properties rebuilt from a document's own headers, such as the combined header
	/// <see cref="Frontmatter.CombineFrontmatter(string)"/> writes. Every value is written the way a value read
	/// from a document is, except a string the headers wrote quoted, which keeps its quoting.
	/// </summary>
	/// <param name="input">The dictionary to serialize.</param>
	/// <param name="documentValues">The properties the document's headers held before they were rebuilt.</param>
	/// <param name="quotedDocumentStrings">The strings the headers wrote as quoted scalars, by key.</param>
	/// <param name="quotedNestedStrings">
	/// The paths of the nested strings the headers wrote quoted, by top-level key (see
	/// <see cref="FindQuotedNestedStrings"/>). Each one still at the same path under the same key keeps its quoting
	/// when YAML 1.1 would read it plain as something else (#263).
	/// </param>
	/// <param name="plainKeys">
	/// The keys the document wrote plain, by top-level key (see <see cref="FindPlainKeys"/>). Each is written plain
	/// again, so a plain <c>2024:</c> key stays an integer key for YAML readers rather than becoming <c>"2024":</c> (#251).
	/// </param>
	/// <returns>A string containing the serialized YAML.</returns>
	internal static string SerializeDocumentValues(Dictionary<string, object> input, IReadOnlyDictionary<string, object> documentValues, IReadOnlyDictionary<string, string> quotedDocumentStrings, IReadOnlyDictionary<string, HashSet<string>>? quotedNestedStrings = null, IReadOnlyDictionary<string, HashSet<string>>? plainKeys = null)
	{
		if (input == null || input.Count == 0)
		{
			return string.Empty;
		}

		if (quotedNestedStrings != null && quotedNestedStrings.Count > 0)
		{
			Dictionary<string, object> marked = new(input.Count);
			foreach (KeyValuePair<string, object> property in input)
			{
				marked[property.Key] = MarkQuotedNestedStrings(property.Key, property.Value, documentValues, quotedNestedStrings);
			}

			input = marked;
		}

		if (quotedDocumentStrings == null || quotedDocumentStrings.Count == 0)
		{
			return Write(Serializer, input, plainKeys);
		}

		System.Text.StringBuilder yaml = new();
		Dictionary<string, object> run = [];
		bool runIsQuoted = false;
		foreach (KeyValuePair<string, object> property in input)
		{
			bool quoted = WasQuotedInDocument(property.Key, property.Value, documentValues, quotedDocumentStrings);
			if (run.Count > 0 && quoted != runIsQuoted)
			{
				yaml.Append(Write(runIsQuoted ? CallerValueSerializer : Serializer, run, plainKeys));
				run = [];
			}

			runIsQuoted = quoted;
			run[property.Key] = property.Value;
		}

		yaml.Append(Write(runIsQuoted ? CallerValueSerializer : Serializer, run, plainKeys));
		return yaml.ToString();
	}

	/// <summary>
	/// Finds the top-level keys of a YAML mapping whose values are written as single- or double-quoted
	/// scalars, which the parsed dictionary does not record.
	/// </summary>
	/// <remarks>
	/// Only the first occurrence of a key counts, as <see cref="TryParseYamlObject"/> keeps only that one. A
	/// scalar with an explicit tag is skipped, since it need not read as a string. Text that does not parse
	/// as a mapping yields no keys.
	/// </remarks>
	/// <param name="input">The YAML text of one block.</param>
	/// <returns>The quoted string values, by key.</returns>
	internal static Dictionary<string, string> FindQuotedTopLevelStrings(string input)
	{
		Dictionary<string, string> quoted = new(StringComparer.Ordinal);
		if (string.IsNullOrWhiteSpace(input))
		{
			return quoted;
		}

		try
		{
			Parser parser = new(new StringReader(input));
			parser.Consume<StreamStart>();
			if (!parser.TryConsume<DocumentStart>(out _) || !parser.TryConsume<MappingStart>(out _))
			{
				return quoted;
			}

			HashSet<string> seen = new(StringComparer.Ordinal);
			while (!parser.TryConsume<MappingEnd>(out _))
			{
				// A complex (mapping or sequence) key has no name to record; its value is skipped like any other.
				string? key = parser.Current is Scalar keyScalar ? keyScalar.Value : null;
				parser.SkipThisAndNestedEvents();
				if (key != null && seen.Add(key) && parser.Current is Scalar valueScalar && IsQuotedString(valueScalar))
				{
					quoted[key] = valueScalar.Value;
				}

				parser.SkipThisAndNestedEvents();
			}
		}
		catch (YamlException)
		{
			quoted.Clear();
		}

		return quoted;
	}

	/// <summary>
	/// Finds the scalars nested inside each top-level value of a YAML mapping that are written plain with no
	/// explicit tag, by their path below that top-level key.
	/// </summary>
	/// <remarks>
	/// Only the first occurrence of a key counts, as <see cref="TryParseYamlObject"/> keeps only that one. A
	/// value reached through an alias or a merge key is not recorded, since its path does not show how its
	/// scalars were written, so those are left to caller quoting. Text that does not parse as a mapping yields
	/// no paths. A path is built from <see cref="KeySegment"/> and <see cref="IndexSegment"/>.
	/// </remarks>
	/// <param name="input">The YAML text of one block.</param>
	/// <returns>The paths of the plain nested scalars, by top-level key.</returns>
	internal static Dictionary<string, HashSet<string>> FindPlainNestedScalars(string input) =>
		FindNestedScalars(input, scalar => scalar.Style == ScalarStyle.Plain && scalar.Tag.IsEmpty);

	/// <summary>
	/// Finds the mapping keys a YAML mapping writes plain with no explicit tag, by top-level key, so a rewritten
	/// header can write them plain again (#251). The parsed dictionary holds every key as a string, so without
	/// this a plain <c>2024:</c>, <c>true:</c> or <c>null:</c> key would come back quoted, and YAML readers would
	/// see a string key where the document had an integer, boolean or null one.
	/// </summary>
	/// <remarks>
	/// The set for a top-level key holds <see cref="string.Empty"/> when that key itself is written plain, and the
	/// path of the value under each plain key nested inside its value, built as <see cref="FindPlainNestedScalars"/>
	/// builds its paths. Only the first occurrence of a key counts, as <see cref="TryParseYamlObject"/> keeps only
	/// that one. Text that does not parse as a mapping yields no keys.
	/// </remarks>
	/// <param name="input">The YAML text of one block.</param>
	/// <returns>The plain keys, by top-level key.</returns>
	internal static Dictionary<string, HashSet<string>> FindPlainKeys(string input)
	{
		Dictionary<string, HashSet<string>> plain = new(StringComparer.Ordinal);
		if (string.IsNullOrWhiteSpace(input))
		{
			return plain;
		}

		try
		{
			Parser parser = new(new StringReader(input));
			parser.Consume<StreamStart>();
			if (!parser.TryConsume<DocumentStart>(out _) || !parser.TryConsume<MappingStart>(out _))
			{
				return plain;
			}

			HashSet<string> seen = new(StringComparer.Ordinal);
			while (!parser.TryConsume<MappingEnd>(out _))
			{
				Scalar? keyScalar = parser.Current is Scalar scalar && !IsPlainMergeKey(scalar) ? scalar : null;
				parser.SkipThisAndNestedEvents();
				if (keyScalar != null && seen.Add(keyScalar.Value))
				{
					HashSet<string> paths = new(StringComparer.Ordinal);
					if (IsPlainKey(keyScalar))
					{
						paths.Add(string.Empty);
					}

					CollectPlainKeys(parser, string.Empty, paths);
					plain[keyScalar.Value] = paths;
				}
				else
				{
					parser.SkipThisAndNestedEvents();
				}
			}
		}
		catch (YamlException)
		{
			plain.Clear();
		}

		return plain;
	}

	/// <summary>
	/// Records the path of the value under every plain key nested in the node the parser is at, and moves past the node.
	/// </summary>
	private static void CollectPlainKeys(IParser parser, string path, HashSet<string> paths)
	{
		switch (parser.Current)
		{
			case SequenceStart:
				parser.MoveNext();
				for (int index = 0; !parser.TryConsume<SequenceEnd>(out _); index++)
				{
					CollectPlainKeys(parser, path + IndexSegment(index), paths);
				}

				break;
			case MappingStart:
				parser.MoveNext();
				HashSet<string> seen = new(StringComparer.Ordinal);
				while (!parser.TryConsume<MappingEnd>(out _))
				{
					Scalar? keyScalar = parser.Current is Scalar scalar && !IsPlainMergeKey(scalar) ? scalar : null;
					parser.SkipThisAndNestedEvents();
					if (keyScalar != null && seen.Add(keyScalar.Value))
					{
						string valuePath = path + KeySegment(keyScalar.Value);
						if (IsPlainKey(keyScalar))
						{
							paths.Add(valuePath);
						}

						CollectPlainKeys(parser, valuePath, paths);
					}
					else
					{
						parser.SkipThisAndNestedEvents();
					}
				}

				break;
			default:
				// A scalar has no keys, and an alias's keys were written at its anchor, not here.
				parser.SkipThisAndNestedEvents();
				break;
		}
	}

	/// <summary>
	/// Reports whether a key scalar is written plain with no explicit tag.
	/// </summary>
	private static bool IsPlainKey(Scalar scalar) => scalar.Style == ScalarStyle.Plain && scalar.Tag.IsEmpty;

	/// <summary>
	/// Finds the strings nested inside each top-level value of a YAML mapping that are written single- or
	/// double-quoted with no explicit tag, by their path below that top-level key, as
	/// <see cref="FindPlainNestedScalars"/> finds the plain ones.
	/// </summary>
	/// <param name="input">The YAML text of one block.</param>
	/// <returns>The paths of the quoted nested strings, by top-level key.</returns>
	internal static Dictionary<string, HashSet<string>> FindQuotedNestedStrings(string input) =>
		FindNestedScalars(input, IsQuotedString);

	/// <summary>
	/// Finds the scalars nested inside each top-level value of a YAML mapping that a predicate selects, by their
	/// path below that top-level key.
	/// </summary>
	/// <param name="input">The YAML text of one block.</param>
	/// <param name="include">Selects the scalars to record.</param>
	/// <returns>The paths of the selected nested scalars, by top-level key.</returns>
	private static Dictionary<string, HashSet<string>> FindNestedScalars(string input, Func<Scalar, bool> include)
	{
		Dictionary<string, HashSet<string>> plain = new(StringComparer.Ordinal);
		if (string.IsNullOrWhiteSpace(input))
		{
			return plain;
		}

		try
		{
			Parser parser = new(new StringReader(input));
			parser.Consume<StreamStart>();
			if (!parser.TryConsume<DocumentStart>(out _) || !parser.TryConsume<MappingStart>(out _))
			{
				return plain;
			}

			HashSet<string> seen = new(StringComparer.Ordinal);
			while (!parser.TryConsume<MappingEnd>(out _))
			{
				string? key = parser.Current is Scalar keyScalar && !IsPlainMergeKey(keyScalar) ? keyScalar.Value : null;
				parser.SkipThisAndNestedEvents();
				if (key != null && seen.Add(key) && parser.Current is MappingStart or SequenceStart)
				{
					HashSet<string> paths = new(StringComparer.Ordinal);
					CollectScalars(parser, string.Empty, paths, include);
					plain[key] = paths;
				}
				else
				{
					parser.SkipThisAndNestedEvents();
				}
			}
		}
		catch (YamlException)
		{
			plain.Clear();
		}

		return plain;
	}

	/// <summary>
	/// Records the path of every scalar a predicate selects in the node the parser is at, and moves past the node.
	/// </summary>
	private static void CollectScalars(IParser parser, string path, HashSet<string> paths, Func<Scalar, bool> include)
	{
		switch (parser.Current)
		{
			case Scalar scalar:
				if (include(scalar))
				{
					paths.Add(path);
				}

				parser.MoveNext();
				break;
			case SequenceStart:
				parser.MoveNext();
				for (int index = 0; !parser.TryConsume<SequenceEnd>(out _); index++)
				{
					CollectScalars(parser, path + IndexSegment(index), paths, include);
				}

				break;
			case MappingStart:
				parser.MoveNext();
				HashSet<string> seen = new(StringComparer.Ordinal);
				while (!parser.TryConsume<MappingEnd>(out _))
				{
					string? key = parser.Current is Scalar keyScalar && !IsPlainMergeKey(keyScalar) ? keyScalar.Value : null;
					parser.SkipThisAndNestedEvents();
					if (key != null && seen.Add(key))
					{
						CollectScalars(parser, path + KeySegment(key), paths, include);
					}
					else
					{
						parser.SkipThisAndNestedEvents();
					}
				}

				break;
			default:
				// An alias: the scalars it names were written at their anchor, not here.
				parser.SkipThisAndNestedEvents();
				break;
		}
	}

	/// <summary>
	/// Reports whether a key scalar is the YAML 1.1 merge key, which only a plain <c>&lt;&lt;</c> is.
	/// </summary>
	private static bool IsPlainMergeKey(Scalar scalar) =>
		scalar.Style == ScalarStyle.Plain && scalar.Tag.IsEmpty && scalar.Value == MergeKey;

	/// <summary>
	/// The path segment for a mapping key. The length prefix keeps one key's text from reading as several segments.
	/// </summary>
	private static string KeySegment(string key) => "k" + key.Length.ToString(CultureInfo.InvariantCulture) + ":" + key;

	/// <summary>
	/// The path segment for a sequence index.
	/// </summary>
	private static string IndexSegment(int index) => "i" + index.ToString(CultureInfo.InvariantCulture) + ";";

	/// <summary>
	/// Returns a value with each string inside it that the document holds at the same path, and wrote plain,
	/// replaced by a <see cref="DocumentScalar"/>, so caller quoting leaves it as written. The mappings and lists
	/// on the way are copied; the caller's value is not changed.
	/// </summary>
	/// <param name="value">The value about to be written.</param>
	/// <param name="documentValue">The document's value at the same path.</param>
	/// <param name="path">The path of both values below their top-level key.</param>
	/// <param name="plainPaths">The paths below that key of the scalars the document wrote plain.</param>
	/// <returns>The value to write.</returns>
	private static object? MarkDocumentScalars(object? value, object? documentValue, string path, HashSet<string> plainPaths) =>
		MarkUnchangedStrings(value, documentValue, path, (text, textPath) =>
			plainPaths.Contains(textPath) && IsWrittenPlainFromDocument(text) ? new DocumentScalar(text) : null);

	/// <summary>
	/// Returns a top-level value with each string inside it that the document holds at the same path under the
	/// same key, and wrote quoted, replaced by a <see cref="QuotedDocumentScalar"/> when YAML 1.1 would read it
	/// plain as something else, so the document serializer keeps it a string for YAML 1.1 readers (#263). The
	/// mappings and lists on the way are copied; the caller's value is not changed.
	/// </summary>
	/// <param name="key">The top-level key.</param>
	/// <param name="value">The value about to be written.</param>
	/// <param name="documentValues">The properties the document's header holds.</param>
	/// <param name="quotedNestedStrings">The paths of the quoted nested strings, by top-level key.</param>
	/// <returns>The value to write.</returns>
	private static object MarkQuotedNestedStrings(string key, object value, IReadOnlyDictionary<string, object> documentValues, IReadOnlyDictionary<string, HashSet<string>>? quotedNestedStrings)
	{
		if (value is string
			|| quotedNestedStrings == null
			|| !quotedNestedStrings.TryGetValue(key, out HashSet<string>? quotedPaths)
			|| quotedPaths.Count == 0
			|| !documentValues.TryGetValue(key, out object? documentValue))
		{
			return value;
		}

		return MarkUnchangedStrings(value, documentValue, string.Empty, (text, textPath) =>
			quotedPaths.Contains(textPath) && NeedsYaml11Quoting(text) ? new QuotedDocumentScalar(text) : null)!;
	}

	/// <summary>
	/// Returns a value with each string inside it that equals the document's string at the same path replaced by
	/// what <paramref name="mark"/> returns for it, or kept when that is null. The mappings and lists on the way
	/// are copied; the caller's value is not changed.
	/// </summary>
	/// <param name="value">The value about to be written.</param>
	/// <param name="documentValue">The document's value at the same path.</param>
	/// <param name="path">The path of both values below their top-level key.</param>
	/// <param name="mark">Gives the replacement for an unchanged string and its path, or null to keep it.</param>
	/// <returns>The value to write.</returns>
	private static object? MarkUnchangedStrings(object? value, object? documentValue, string path, Func<string, string, object?> mark)
	{
		switch (value)
		{
			case string text when documentValue is string documentText
				&& string.Equals(text, documentText, StringComparison.Ordinal):
				return mark(text, path) ?? text;
			case IDictionary<string, object> mapping when documentValue is IDictionary<string, object> documentMapping:
				Dictionary<string, object> markedMapping = new(mapping.Count);
				foreach (KeyValuePair<string, object> entry in mapping)
				{
					markedMapping[entry.Key] = documentMapping.TryGetValue(entry.Key, out object? documentEntry)
						? MarkUnchangedStrings(entry.Value, documentEntry, path + KeySegment(entry.Key), mark)!
						: entry.Value;
				}

				return markedMapping;
			case IList<object> list when documentValue is IList<object> documentList:
				List<object> markedList = new(list.Count);
				for (int index = 0; index < list.Count; index++)
				{
					markedList.Add(index < documentList.Count
						? MarkUnchangedStrings(list[index], documentList[index], path + IndexSegment(index), mark)!
						: list[index]);
				}

				return markedList;
			default:
				return value;
		}
	}

	/// <summary>
	/// Reports whether the document serializer writes a string plain while the caller serializer quotes it,
	/// which is the case for text YAML 1.1 reads as a boolean or number, such as <c>no</c> or <c>12:30</c>.
	/// </summary>
	private static bool NeedsYaml11Quoting(string text) =>
		IsWrittenPlainFromDocument(text)
		&& !string.Equals(CallerValueSerializer.Serialize(text).TrimEnd('\r', '\n'), text, StringComparison.Ordinal);

	/// <summary>
	/// Reports whether the document serializer writes a string as a plain scalar of the same text, which is how
	/// a string read from a plain document scalar is written when its value is unchanged.
	/// </summary>
	private static bool IsWrittenPlainFromDocument(string text) =>
		text.Length > 0 && string.Equals(Serializer.Serialize(text).TrimEnd('\r', '\n'), text, StringComparison.Ordinal);

	/// <summary>
	/// Reports whether a scalar is written single- or double-quoted with no explicit tag, so it reads as a string.
	/// </summary>
	private static bool IsQuotedString(Scalar scalar) =>
		scalar.Style is ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted && scalar.Tag.IsEmpty;

	/// <summary>
	/// Reports whether a value is a string the document's header wrote quoted.
	/// </summary>
	/// <remarks>
	/// A key the header holds takes its quoting from the header's value for that key. A key the header does not
	/// hold, such as one a rebuilt header renamed or merged its value into, counts as quoted when the header
	/// quoted the same string under some key.
	/// </remarks>
	private static bool WasQuotedInDocument(string key, object value, IReadOnlyDictionary<string, object> documentValues, IReadOnlyDictionary<string, string>? quotedDocumentStrings)
	{
		if (value is not string text || quotedDocumentStrings == null || quotedDocumentStrings.Count == 0)
		{
			return false;
		}

		if (documentValues.ContainsKey(key))
		{
			return quotedDocumentStrings.TryGetValue(key, out string? quotedText) && string.Equals(quotedText, text, StringComparison.Ordinal);
		}

		return quotedDocumentStrings.Any(quotedString => string.Equals(quotedString.Value, text, StringComparison.Ordinal));
	}

	/// <summary>
	/// Reports whether a value is the one the document's header already holds for its key.
	/// </summary>
	/// <param name="key">The property name.</param>
	/// <param name="value">The value about to be written.</param>
	/// <param name="documentValues">The properties the document's existing header holds.</param>
	/// <returns>true if the header holds the key and its value serializes the same way; otherwise, false.</returns>
	private static bool IsUnchangedDocumentValue(string key, object value, IReadOnlyDictionary<string, object> documentValues)
	{
		if (!documentValues.TryGetValue(key, out object? documentValue))
		{
			return false;
		}

		if (ReferenceEquals(value, documentValue))
		{
			return true;
		}

		return Serialize(Serializer, new Dictionary<string, object> { [key] = value })
			== Serialize(Serializer, new Dictionary<string, object> { [key] = documentValue });
	}

	/// <summary>
	/// Creates a deep clone of a value, handling nested dictionaries and collections.
	/// </summary>
	private static object DeepCloneValue(object value)
	{
		return value switch
		{
			Dictionary<string, object> dict => dict.ToDictionary(
				kvp => kvp.Key,
				kvp => DeepCloneValue(kvp.Value)),
			Dictionary<object, object> dict => dict.ToDictionary(
				kvp => kvp.Key?.ToString() ?? string.Empty,
				kvp => DeepCloneValue(kvp.Value)),
			IList<object> list => list.Select(DeepCloneValue).ToList(),
			System.Collections.IList list => list.Cast<object>().Select(DeepCloneValue).ToList(),
			_ => value // For primitive types and strings, which are immutable
		};
	}

	/// <summary>
	/// Converts a deserialized value to the appropriate type.
	/// </summary>
	/// <remarks>
	/// YamlDotNet resolves every alias to the same object as its anchor, so an alias inside its own anchor
	/// makes a cyclic graph and nested aliases make a graph far larger than its text. Copying either one
	/// recursively would overflow the stack, which cannot be caught, or exhaust memory, so both are
	/// rejected with an <see cref="InvalidOperationException"/> that reports the block as unreadable.
	/// </remarks>
	private static object ConvertValue(object? value, ConversionState state)
	{
		if (++state.ValueCount > MaxExpandedValues)
		{
			throw new InvalidOperationException($"The YAML expands to more than {MaxExpandedValues} values.");
		}

		if (value is QuotedMergeKey)
		{
			return MergeKey;
		}

		if (value is not System.Collections.IEnumerable or string)
		{
			// A null stays null so it is written back as a null rather than as an empty string. The
			// dictionaries this feeds are typed as non-nullable for compatibility, so the null is forgiven.
			return value!;
		}

		if (!state.Ancestors.Add(value))
		{
			throw new InvalidOperationException("The YAML contains an alias that refers to itself.");
		}

		object converted = value switch
		{
			Dictionary<object, object> dict => ResolveMergeKeys(dict, state).ToDictionary(
				kvp => kvp.Key is null ? string.Empty : ScalarKey(kvp.Key),
				kvp => ConvertValue(kvp.Value, state)),
			List<object> list => list.Select(item => ConvertValue(item, state)).ToList(),
			System.Collections.IList list => list.Cast<object>().Select(item => ConvertValue(item, state)).ToList(),
			_ => value
		};

		state.Ancestors.Remove(value);
		return converted;
	}

	/// <summary>
	/// Returns a mapping's entries with its YAML 1.1 merge key (<c>&lt;&lt;: *anchor</c>) resolved into the
	/// keys it merges, as Jekyll, PyYAML and js-yaml read it, rather than kept as a literal <c>&lt;&lt;</c> key.
	/// </summary>
	/// <remarks>
	/// The merged keys take the merge key's place. A key written in the mapping itself wins over a merged
	/// one wherever it appears, and in a sequence of mappings an earlier mapping wins over a later one, as
	/// the merge key type specifies. A merge key whose value is neither a mapping nor a sequence of mappings
	/// is kept as an ordinary key. A mapping merged into itself is rejected as a cycle, and merged keys count
	/// towards <see cref="MaxExpandedValues"/>, so both report the block as unreadable.
	/// </remarks>
	private static List<KeyValuePair<object, object>> ResolveMergeKeys(Dictionary<object, object> mapping, ConversionState state)
	{
		if (!mapping.TryGetValue(MergeKey, out object? merge) || !TryGetMergeSources(merge, out List<Dictionary<object, object>>? sources))
		{
			return [.. mapping];
		}

		HashSet<string> written = [.. mapping.Keys.Where(key => key is not MergeKey).Select(ScalarKey)];
		List<KeyValuePair<object, object>> resolved = [];
		foreach (KeyValuePair<object, object> pair in mapping)
		{
			if (pair.Key is not MergeKey)
			{
				resolved.Add(pair);
				continue;
			}

			foreach (Dictionary<object, object> source in sources)
			{
				AddMergedKeys(source, written, resolved, state);
			}
		}

		return resolved;
	}

	/// <summary>
	/// Adds the keys of one merged mapping, its own merge keys resolved, that are not already written.
	/// </summary>
	private static void AddMergedKeys(Dictionary<object, object> source, HashSet<string> written, List<KeyValuePair<object, object>> resolved, ConversionState state)
	{
		if (!state.Ancestors.Add(source))
		{
			throw new InvalidOperationException("The YAML merges a mapping into itself.");
		}

		foreach (KeyValuePair<object, object> merged in ResolveMergeKeys(source, state))
		{
			if (++state.ValueCount > MaxExpandedValues)
			{
				throw new InvalidOperationException($"The YAML expands to more than {MaxExpandedValues} values.");
			}

			if (written.Add(ScalarKey(merged.Key)))
			{
				resolved.Add(merged);
			}
		}

		state.Ancestors.Remove(source);
	}

	/// <summary>
	/// Reads the value of a merge key as the mappings it merges: a single mapping, or a sequence of them.
	/// </summary>
	private static bool TryGetMergeSources(object? merge, [NotNullWhen(true)] out List<Dictionary<object, object>>? sources)
	{
		sources = merge switch
		{
			Dictionary<object, object> mapping => [mapping],
			List<object> list when list.All(item => item is Dictionary<object, object>) => [.. list.Cast<Dictionary<object, object>>()],
			_ => null,
		};

		return sources is not null;
	}

	/// <summary>
	/// Returns the text of a mapping key.
	/// </summary>
	/// <remarks>
	/// A complex key (<c>? [a, b]</c> or <c>? {x: 1}</c>) deserializes to a list or dictionary, whose
	/// <see cref="object.ToString"/> is its .NET type name. Writing that back would replace the key, so the
	/// block is reported as unreadable instead with an <see cref="InvalidOperationException"/>, and the
	/// callers leave it alone.
	/// </remarks>
	private static string ScalarKey(object key) => key switch
	{
		QuotedMergeKey => MergeKey,
		System.Collections.IEnumerable and not string => throw new InvalidOperationException("The YAML contains a key that is not a scalar."),
		_ => key.ToString()!,
	};

	/// <summary>
	/// Reports whether a YAML document holds a tag that <see cref="TryParseYamlObject"/> drops while reading it,
	/// such as R Markdown's <c>!r</c> or <c>!expr</c>, or <c>!!binary</c>, <c>!!set</c> or <c>!!omap</c>.
	/// </summary>
	/// <remarks>
	/// Such a document can be read, but the values read from it no longer say what the tag said, so writing
	/// them back would silently lose the tag. The core tags that only restate a node's kind or type
	/// (<c>!!str</c>, <c>!!null</c>, <c>!!bool</c>, <c>!!int</c>, <c>!!float</c>, <c>!!seq</c>, <c>!!map</c> and the
	/// non-specific <c>!</c>) are read faithfully, so they are not reported.
	/// </remarks>
	/// <param name="input">The YAML text.</param>
	/// <returns>true if reading the document drops a tag; otherwise, false.</returns>
	internal static bool HoldsDroppedTag(string input)
	{
		if (string.IsNullOrWhiteSpace(input))
		{
			return false;
		}

		try
		{
			Parser parser = new(new StringReader(input));
			while (parser.MoveNext())
			{
				if (parser.Current is NodeEvent { Tag.IsEmpty: false } node && TagTolerantParser.KindOf(node.Tag.Value) == CoreTag.None)
				{
					return true;
				}
			}
		}
		catch (YamlException)
		{
			return false;
		}

		return false;
	}

	/// <summary>
	/// The core tags <see cref="TagTolerantParser"/> reads faithfully.
	/// </summary>
	private enum CoreTag
	{
		None,
		String,
		Null,
		Scalar,
		Collection,
	}

	/// <summary>
	/// Removes the tags from a document's nodes, so YamlDotNet, which has no mapping for them, does not reject
	/// the whole document with "Encountered an unresolved tag" (#243).
	/// </summary>
	/// <remarks>
	/// <c>!!str</c> and the non-specific <c>!</c> make a scalar a string, as a quoted scalar is.
	/// <c>!!null</c> makes it null. <c>!!bool</c>, <c>!!int</c> and <c>!!float</c> have the value resolved as a plain
	/// scalar would be, and <c>!!seq</c> and <c>!!map</c> only restate the collection's kind. Any other tag is
	/// dropped, so its node is read as the untagged scalar or collection it is written as.
	/// <see cref="HoldsDroppedTag"/> reports a document that holds such a tag.
	/// </remarks>
	private sealed class TagTolerantParser(IParser parser) : IParser
	{
		private const string CoreTagPrefix = "tag:yaml.org,2002:";

		public ParsingEvent? Current { get; private set; }

		public bool MoveNext()
		{
			if (!parser.MoveNext())
			{
				Current = null;
				return false;
			}

			Current = parser.Current switch
			{
				Scalar { Tag.IsEmpty: false } scalar => Untagged(scalar),
				MappingStart { Tag.IsEmpty: false } mapping => new MappingStart(mapping.Anchor, TagName.Empty, mapping.IsImplicit, mapping.Style, mapping.Start, mapping.End),
				SequenceStart { Tag.IsEmpty: false } sequence => new SequenceStart(sequence.Anchor, TagName.Empty, sequence.IsImplicit, sequence.Style, sequence.Start, sequence.End),
				_ => parser.Current,
			};
			return true;
		}

		/// <summary>
		/// Classifies a tag as one of the core tags read faithfully, or as one that is dropped.
		/// </summary>
		/// <param name="tag">The tag's full name, such as <c>tag:yaml.org,2002:str</c>.</param>
		/// <returns>The kind of core tag, or <see cref="CoreTag.None"/> for a tag reading drops.</returns>
		internal static CoreTag KindOf(string tag) => tag switch
		{
			"!" or CoreTagPrefix + "str" => CoreTag.String,
			CoreTagPrefix + "null" => CoreTag.Null,
			CoreTagPrefix + "bool" or CoreTagPrefix + "int" or CoreTagPrefix + "float" => CoreTag.Scalar,
			CoreTagPrefix + "seq" or CoreTagPrefix + "map" => CoreTag.Collection,
			_ => CoreTag.None,
		};

		private static Scalar Untagged(Scalar scalar) => KindOf(scalar.Tag.Value) switch
		{
			CoreTag.String => new Scalar(scalar.Anchor, TagName.Empty, scalar.Value, scalar.Style is ScalarStyle.Plain or ScalarStyle.Any ? ScalarStyle.DoubleQuoted : scalar.Style, false, true, scalar.Start, scalar.End),
			CoreTag.Null => new Scalar(scalar.Anchor, TagName.Empty, string.Empty, ScalarStyle.Plain, true, false, scalar.Start, scalar.End),
			CoreTag.Scalar => new Scalar(scalar.Anchor, TagName.Empty, scalar.Value, ScalarStyle.Plain, true, false, scalar.Start, scalar.End),
			_ => new Scalar(scalar.Anchor, TagName.Empty, scalar.Value, scalar.Style, scalar.IsPlainImplicit, scalar.IsQuotedImplicit, scalar.Start, scalar.End),
		};
	}

	/// <summary>
	/// Replaces a single- or double-quoted <c>&lt;&lt;</c> scalar with <see cref="QuotedMergeKey"/>, so that
	/// <see cref="ResolveMergeKeys"/> resolves only a plain <c>&lt;&lt;</c> as a merge, as YAML 1.1, PyYAML and
	/// js-yaml do. The stand-in is turned back into <c>&lt;&lt;</c> when the block is converted.
	/// </summary>
	private sealed class QuotedMergeKeyParser(IParser parser) : IParser
	{
		public ParsingEvent? Current { get; private set; }

		public bool MoveNext()
		{
			if (!parser.MoveNext())
			{
				Current = null;
				return false;
			}

			Current = parser.Current is Scalar { Value: MergeKey, Style: not (ScalarStyle.Plain or ScalarStyle.Any) } scalar
				? new Scalar(scalar.Anchor, scalar.Tag, QuotedMergeKey, scalar.Style, scalar.IsPlainImplicit, scalar.IsQuotedImplicit, scalar.Start, scalar.End)
				: parser.Current;
			return true;
		}
	}

	/// <summary>
	/// Tracks one block's conversion: the containers on the path being converted, to find a cycle, and
	/// the number of values converted so far, to bound alias expansion.
	/// </summary>
	private sealed class ConversionState
	{
		public HashSet<object> Ancestors { get; } = new(ReferenceComparer.Instance);

		public int ValueCount { get; set; }
	}

	/// <summary>
	/// Writes <see cref="DateTimeOffset"/>, <see cref="System.Version"/>, <see cref="System.Numerics.BigInteger"/>,
	/// <c>nint</c> and <c>nuint</c>, on .NET 6 or later <c>DateOnly</c>, <c>TimeOnly</c> and <c>Half</c>, and on
	/// .NET 7 or later <c>Int128</c> and <c>UInt128</c>, as one invariant scalar. Without it YamlDotNet writes each
	/// as a mapping of its public properties, or as <c>{}</c> when it has none, so the date, version or number is lost.
	/// </summary>
	/// <remarks>
	/// Dates are written plain in ISO 8601, so YAML readers such as Jekyll resolve them as timestamps. A time
	/// is double-quoted, since YAML 1.1 reads a plain <c>10:30:00</c> as a base-60 number. A version is written
	/// as a string, which quotes one such as <c>1.2</c> that would otherwise read back as a number. A
	/// <c>TimeSpan</c> is double-quoted in its invariant <c>"c"</c> format for the same reason as a time (#225).
	/// A <c>double</c> or <c>float</c> in exponent form gets a <c>.</c> in its mantissa, as in <c>1.0E+20</c>,
	/// since YAML 1.1 reads <c>1E+20</c> as a string while YAML 1.2 reads either as a float (#225). Every
	/// format is culture-invariant, unlike YamlDotNet's own <c>DateOnly</c> and <c>TimeOnly</c> converters.
	/// The numbers are written plain, so they read back as numbers. A <c>Half</c> is written in its shortest
	/// round-trip form, with a <c>.0</c> before any exponent so YAML 1.1 readers also take it for a float,
	/// and as <c>.inf</c>, <c>-.inf</c> or <c>.nan</c> when it is not finite, as YAML spells those.
	/// </remarks>
	private sealed class InvariantScalarTypeConverter : IYamlTypeConverter
	{
		public bool Accepts(Type type) =>
			type == typeof(DateTimeOffset)
			|| type == typeof(System.Version)
			|| type == typeof(TimeSpan)
			|| type == typeof(double)
			|| type == typeof(float)
			|| type == typeof(System.Numerics.BigInteger)
			|| type == typeof(nint)
			|| type == typeof(nuint)
#if NET6_0_OR_GREATER
			|| type == typeof(DateOnly)
			|| type == typeof(TimeOnly)
			|| type == typeof(Half)
#endif
#if NET7_0_OR_GREATER
			|| type == typeof(Int128)
			|| type == typeof(UInt128)
#endif
			;

		// The converter is registered on the serializer only; reading leaves these values as the scalars written.
		public object? ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer) =>
			throw new NotSupportedException("This converter only writes values.");

		public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer)
		{
			CultureInfo culture = CultureInfo.InvariantCulture;
			switch (value)
			{
				case DateTimeOffset dateTimeOffset:
					emitter.Emit(new Scalar(dateTimeOffset.ToString("O", culture)));
					break;
				case TimeSpan duration:
					emitter.Emit(new Scalar(null, null, duration.ToString("c", culture), ScalarStyle.DoubleQuoted, true, true));
					break;
				case double number:
					emitter.Emit(new Scalar(FormatFloat(number, number.ToString("R", culture))));
					break;
				case float number:
					emitter.Emit(new Scalar(FormatFloat(number, number.ToString("R", culture))));
					break;
#if NET6_0_OR_GREATER
				case DateOnly date:
					emitter.Emit(new Scalar(date.ToString("yyyy-MM-dd", culture)));
					break;
				case TimeOnly time:
					emitter.Emit(new Scalar(null, null, time.ToString("HH:mm:ss.FFFFFFF", culture), ScalarStyle.DoubleQuoted, true, true));
					break;
				case Half half:
					emitter.Emit(new Scalar(FormatHalf(half)));
					break;
#endif
#if NET7_0_OR_GREATER
				case Int128 or UInt128:
					emitter.Emit(new Scalar(((IFormattable)value).ToString(null, culture)));
					break;
#endif
				case System.Numerics.BigInteger integer:
					emitter.Emit(new Scalar(integer.ToString(culture)));
					break;
				case nint native:
					emitter.Emit(new Scalar(((long)native).ToString(culture)));
					break;
				case nuint native:
					emitter.Emit(new Scalar(((ulong)native).ToString(culture)));
					break;
				default:
					// A Version, which Accepts leaves as the only other type.
					serializer(value?.ToString(), typeof(string));
					break;
			}
		}

		/// <summary>
		/// Writes a floating-point number so that YAML 1.1 and YAML 1.2 readers both read a float. Infinity and
		/// NaN take YAML's own spellings. An exponent form such as <c>1E+20</c> gets <c>.0</c> after its mantissa,
		/// since YAML 1.1's float pattern needs a <c>.</c>; the exponent is already signed.
		/// </summary>
		/// <param name="number">The number, widened to a double.</param>
		/// <param name="text">The number's invariant round-trip text.</param>
		/// <returns>The text to write as a plain scalar.</returns>
		private static string FormatFloat(double number, string text)
		{
			if (double.IsNaN(number))
			{
				return ".nan";
			}

			if (double.IsInfinity(number))
			{
				return number > 0 ? ".inf" : "-.inf";
			}

			int exponent = text.IndexOfAny(['E', 'e']);
			return exponent >= 0 && text.IndexOf('.', 0, exponent) < 0
				? text[..exponent] + ".0" + text[exponent..]
				: text;
		}
#if NET6_0_OR_GREATER

		/// <summary>
		/// Spells a <see cref="Half"/> as a YAML float: its shortest round-trip text, with <c>.0</c> added before
		/// an exponent that has no fraction ahead of it, or YAML's <c>.inf</c>, <c>-.inf</c> and <c>.nan</c>.
		/// </summary>
		/// <param name="value">The value to write.</param>
		/// <returns>The scalar text.</returns>
		private static string FormatHalf(Half value)
		{
			if (Half.IsNaN(value))
			{
				return ".nan";
			}

			if (Half.IsInfinity(value))
			{
				return Half.IsNegative(value) ? "-.inf" : ".inf";
			}

			string text = value.ToString("R", CultureInfo.InvariantCulture);
			int exponent = text.IndexOf('E');
			return exponent >= 0 && text.IndexOf('.') < 0 ? text.Insert(exponent, ".0") : text;
		}
#endif
	}

	/// <summary>
	/// Writes a <c>System.Text.Json</c> <c>JsonElement</c> or <c>JsonNode</c> as the value it holds: an object as
	/// a mapping, an array as a sequence, and a string, number, boolean or null as that scalar. Without it
	/// YamlDotNet writes each as a mapping of its public properties, such as <c>ValueKind: String</c>, so a
	/// <c>Dictionary&lt;string, object&gt;</c> deserialized from JSON loses every value (#241).
	/// </summary>
	/// <remarks>
	/// The types are matched by name, so the library needs no <c>System.Text.Json</c> reference on .NET
	/// Standard. The value's JSON text is read as YAML, of which JSON is a subset, and the result is written
	/// like any other caller value, so a JSON string such as <c>"no"</c> is still quoted for YAML 1.1 readers.
	/// </remarks>
	private sealed class JsonValueTypeConverter : IYamlTypeConverter
	{
		private const string JsonElementTypeName = "System.Text.Json.JsonElement";

		private const string JsonNodeTypeName = "System.Text.Json.Nodes.JsonNode";

		/// <summary>
		/// Reads the JSON text. It is the shared deserializer's configuration, so an unquoted number or
		/// boolean becomes that CLR value and a quoted string stays a string.
		/// </summary>
		private static readonly IDeserializer JsonTextDeserializer = new DeserializerBuilder()
			.WithNamingConvention(NullNamingConvention.Instance)
			.WithAttemptingUnquotedStringTypeDeserialization()
			.Build();

		public bool Accepts(Type type) => type.FullName == JsonElementTypeName || IsJsonNode(type);

		// The converter is registered on the serializer only; reading never produces these types.
		public object? ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer) =>
			throw new NotSupportedException("This converter only writes values.");

		public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer)
		{
			object? plain = ToPlainValue(value);
			serializer(plain, plain?.GetType() ?? typeof(object));
		}

		/// <summary>
		/// Converts a JSON value to the dictionaries, lists and scalars YamlDotNet writes natively.
		/// </summary>
		/// <param name="value">A <c>JsonElement</c> or <c>JsonNode</c>, or null.</param>
		/// <returns>The value's plain equivalent, or null for a JSON null.</returns>
		private static object? ToPlainValue(object? value)
		{
			string? json = value is null ? null : GetJsonText(value);
			return string.IsNullOrEmpty(json) ? null : JsonTextDeserializer.Deserialize<object?>(json!);
		}

		private static bool IsJsonNode(Type type)
		{
			for (Type? current = type; current is not null; current = current.BaseType)
			{
				if (current.FullName == JsonNodeTypeName)
				{
					return true;
				}
			}

			return false;
		}

		/// <summary>
		/// Gets the value's JSON text: <c>JsonElement.GetRawText()</c>, or <c>JsonNode.ToJsonString()</c>.
		/// A default <c>JsonElement</c>, which holds nothing, reads as null.
		/// </summary>
		private static string? GetJsonText(object value)
		{
			Type type = value.GetType();
			if (type.FullName == JsonElementTypeName)
			{
				object? kind = type.GetProperty("ValueKind")?.GetValue(value);
				return kind?.ToString() == "Undefined"
					? null
					: (string?)type.GetMethod("GetRawText", Type.EmptyTypes)?.Invoke(value, null);
			}

			System.Reflection.MethodInfo? toJsonString = type.GetMethods()
				.FirstOrDefault(method => method.Name == "ToJsonString" && method.GetParameters().Length == 1);
			return (string?)toJsonString?.Invoke(value, [null]);
		}
	}

	/// <summary>
	/// Double-quotes any string that starts or ends with whitespace, or that holds a carriage return, NEL,
	/// LINE SEPARATOR or PARAGRAPH SEPARATOR. YAML strips edge whitespace from a plain scalar, and
	/// <c>WithQuotingNecessaryStrings</c> does not quote a string that ends in a tab. A string with <c>\r</c> or
	/// U+0085 would otherwise be written as a block scalar, whose line breaks all read back as <c>\n</c>. A
	/// string with U+2028 or U+2029 would be written as a block scalar holding the raw separator, which YAML 1.2
	/// readers such as js-yaml do not take for a line break, so they read the next line's indentation into the
	/// value (#265). Double-quoted, the separators are written as the <c>\L</c> and <c>\P</c> escapes. Without this
	/// the value would come back changed on the next read.
	/// </summary>
	/// <remarks>
	/// It also double-quotes strings that a reader would not take for strings although
	/// <c>quoteYaml1_1Strings</c> leaves them plain. That flag replaces YAML 1.2's float pattern with
	/// YAML 1.1's, which needs a <c>.</c> and a signed exponent, so <c>1e3</c> or <c>2e10</c> would be read back
	/// as numbers by this library and by js-yaml (#228). It also leaves YAML 1.1's value indicator <c>=</c> and
	/// merge indicator <c>&lt;&lt;</c> plain, which PyYAML's <c>safe_load</c> cannot construct, so it rejects the
	/// whole header (#230). The document serializer already quotes the float spellings, and a plain
	/// <c>=</c> or <c>&lt;&lt;</c> it writes quoted only stops a YAML 1.1 reader from failing on it.
	/// </remarks>
	private sealed class EdgeWhitespaceQuotingEventEmitter(IEventEmitter nextEmitter) : ChainedEventEmitter(nextEmitter)
	{
		private static readonly char[] NormalizedLineBreaks = ['\r', '\u0085', '\u2028', '\u2029'];

		/// <summary>
		/// The YAML 1.2 core schema's float pattern, without the <c>.inf</c> and <c>.nan</c> spellings, which
		/// the YAML 1.1 quoting already covers.
		/// </summary>
		private static readonly Regex Yaml12Float = new(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

		public override void Emit(ScalarEventInfo eventInfo, IEmitter emitter)
		{
			if (eventInfo.Source.Value is string { Length: > 0 } text
				&& (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]) || text.IndexOfAny(NormalizedLineBreaks) >= 0
					|| IsNonStringLookalike(text)))
			{
				eventInfo.Style = ScalarStyle.DoubleQuoted;
			}

			base.Emit(eventInfo, emitter);
		}

		private static bool IsNonStringLookalike(string text) =>
			text is "=" or MergeKey || Yaml12Float.IsMatch(text);
	}

	/// <summary>
	/// Writes plain each mapping key the document wrote plain (#251). The serializer sees every key as a string
	/// and quotes one that would otherwise read as a number, boolean or null, such as <c>2024</c> or <c>true</c>,
	/// which turns a key the document meant as an integer or boolean into a string.
	/// </summary>
	/// <remarks>
	/// The emitter follows the mappings and sequences being written to know where each key is, as the path
	/// <see cref="FindPlainKeys"/> records for it. A key the document did not write, such as a string key a
	/// caller adds, keeps the serializer's quoting.
	/// </remarks>
	private sealed class PlainDocumentKeyEmitter(IEmitter inner, IReadOnlyDictionary<string, HashSet<string>> plainKeys) : IEmitter
	{
		private readonly Stack<Frame> frames = new();

		public void Emit(ParsingEvent @event)
		{
			switch (@event)
			{
				case MappingStart or SequenceStart:
				{
					(string? topKey, string? path) = Advance(null);
					frames.Push(new Frame(@event is MappingStart, topKey, path));
					break;
				}

				case MappingEnd or SequenceEnd:
					frames.Pop();
					break;
				case Scalar scalar:
					Advance(scalar);
					if (frames.Count > 0
						&& frames.Peek() is { IsMapping: true, ExpectKey: false, ValueTopKey: string valueTopKey, ValuePath: string valuePath } parent
						&& parent.LastKey == scalar
						&& scalar.Style != ScalarStyle.Plain
						&& plainKeys.TryGetValue(valueTopKey, out HashSet<string>? paths)
						&& paths.Contains(valuePath))
					{
						@event = new Scalar(scalar.Anchor, TagName.Empty, scalar.Value, ScalarStyle.Plain, true, false, scalar.Start, scalar.End);
					}

					break;
				default:
					break;
			}

			inner.Emit(@event);
		}

		/// <summary>
		/// Moves past one node in the collection being written, and returns where that node is.
		/// </summary>
		/// <param name="scalar">The node when it is a scalar; null for a mapping or sequence.</param>
		/// <returns>The top-level key the node is under and its path below it; nulls when unknown.</returns>
		private (string? TopKey, string? Path) Advance(Scalar? scalar)
		{
			if (frames.Count == 0)
			{
				return (null, null);
			}

			Frame parent = frames.Peek();
			if (!parent.IsMapping)
			{
				string? path = parent.Path is null ? null : parent.Path + IndexSegment(parent.Index);
				parent.Index++;
				return (parent.TopKey, path);
			}

			if (!parent.ExpectKey)
			{
				parent.ExpectKey = true;
				return (parent.ValueTopKey, parent.ValuePath);
			}

			// A key: the value after it is at the key's path. A complex key has no path.
			parent.ExpectKey = false;
			parent.LastKey = scalar;
			if (scalar is null)
			{
				(parent.ValueTopKey, parent.ValuePath) = (null, null);
			}
			else if (frames.Count == 1)
			{
				(parent.ValueTopKey, parent.ValuePath) = (scalar.Value, string.Empty);
			}
			else
			{
				(parent.ValueTopKey, parent.ValuePath) = (parent.TopKey, parent.Path is null ? null : parent.Path + KeySegment(scalar.Value));
			}

			return (null, null);
		}

		private sealed class Frame(bool isMapping, string? topKey, string? path)
		{
			public bool IsMapping { get; } = isMapping;
			public string? TopKey { get; } = topKey;
			public string? Path { get; } = path;
			public bool ExpectKey { get; set; } = true;
			public int Index { get; set; }
			public Scalar? LastKey { get; set; }
			public string? ValueTopKey { get; set; }
			public string? ValuePath { get; set; }
		}
	}

	/// <summary>
	/// Passes events to an emitter, standing in for each character outside the Basic Multilingual Plane in a
	/// scalar with characters the emitter writes as they are. <see cref="Decode"/> turns the written stand-ins
	/// back into the characters.
	/// </summary>
	/// <remarks>
	/// A character U+10000 to U+10FFFF is written as U+FDD0, two characters from U+E000 to U+E3FF that carry its
	/// upper and lower ten bits, and U+FDD1. A U+FDD0 the scalar already holds is written as U+FDD0 U+FDD1, so
	/// every U+FDD0 in the output starts a stand-in and no text a caller supplies can be mistaken for one.
	/// A lone surrogate is passed through, and the emitter still escapes it.
	/// </remarks>
	private sealed class SupplementaryCharacterEmitter(IEmitter inner) : IEmitter
	{
		private const char Open = '\uFDD0';
		private const char Close = '\uFDD1';
		private const char PayloadBase = '\uE000';
		private const int PayloadBits = 10;
		private const int PayloadMask = (1 << PayloadBits) - 1;
		private const int FirstSupplementary = 0x10000;

		public void Emit(ParsingEvent @event)
		{
			if (@event is Scalar scalar && NeedsEncoding(scalar.Value))
			{
				@event = new Scalar(scalar.Anchor, scalar.Tag, Encode(scalar.Value), scalar.Style, scalar.IsPlainImplicit, scalar.IsQuotedImplicit, scalar.Start, scalar.End);
			}

			inner.Emit(@event);
		}

		/// <summary>
		/// Turns the stand-ins in serialized text back into the characters they stand for.
		/// </summary>
		/// <param name="yaml">The text the emitter wrote.</param>
		/// <returns>The text with every stand-in replaced.</returns>
		public static string Decode(string yaml)
		{
			int start = yaml.IndexOf(Open);
			if (start < 0)
			{
				return yaml;
			}

			System.Text.StringBuilder result = new(yaml.Length);
			result.Append(yaml, 0, start);
			for (int i = start; i < yaml.Length; i++)
			{
				char c = yaml[i];
				if (c != Open)
				{
					result.Append(c);
				}
				else if (i + 1 < yaml.Length && yaml[i + 1] == Close)
				{
					result.Append(Open);
					i++;
				}
				else
				{
					int codePoint = FirstSupplementary + ((yaml[i + 1] - PayloadBase) << PayloadBits) + (yaml[i + 2] - PayloadBase);
					result.Append(char.ConvertFromUtf32(codePoint));
					i += 3;
				}
			}

			return result.ToString();
		}

		private static bool NeedsEncoding(string value)
		{
			for (int i = 0; i < value.Length; i++)
			{
				if (value[i] == Open || (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])))
				{
					return true;
				}
			}

			return false;
		}

		private static string Encode(string value)
		{
			System.Text.StringBuilder result = new(value.Length * 2);
			for (int i = 0; i < value.Length; i++)
			{
				char c = value[i];
				if (c == Open)
				{
					result.Append(Open).Append(Close);
				}
				else if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
				{
					int offset = char.ConvertToUtf32(c, value[i + 1]) - FirstSupplementary;
					result.Append(Open)
						.Append((char)(PayloadBase + (offset >> PayloadBits)))
						.Append((char)(PayloadBase + (offset & PayloadMask)))
						.Append(Close);
					i++;
				}
				else
				{
					result.Append(c);
				}
			}

			return result.ToString();
		}
	}

	/// <summary>
	/// A string read from a document's plain scalar that is written plain again, inside a value the caller
	/// otherwise changed (#242).
	/// </summary>
	/// <param name="Text">The string.</param>
	private sealed record DocumentScalar(string Text);

	/// <summary>
	/// Writes a <see cref="DocumentScalar"/> as a plain scalar. A type converter emits its scalar directly, so the
	/// caller serializer's YAML 1.1 quoting does not apply to it.
	/// </summary>
	private sealed class DocumentScalarTypeConverter : IYamlTypeConverter
	{
		public bool Accepts(Type type) => type == typeof(DocumentScalar);

		// The converter is registered on the serializer only; reading never produces this type.
		public object? ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer) =>
			throw new NotSupportedException("This converter only writes values.");

		public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer) =>
			emitter.Emit(new Scalar(null, null, ((DocumentScalar)value!).Text, ScalarStyle.Plain, true, false));
	}

	/// <summary>
	/// A string read from a document's quoted scalar that YAML 1.1 would read as something else if it were
	/// written plain, inside a value written as the document wrote it (#263).
	/// </summary>
	/// <param name="Text">The string.</param>
	private sealed record QuotedDocumentScalar(string Text);

	/// <summary>
	/// Writes a <see cref="QuotedDocumentScalar"/> double-quoted, as the caller serializer writes such a string.
	/// </summary>
	private sealed class QuotedDocumentScalarTypeConverter : IYamlTypeConverter
	{
		public bool Accepts(Type type) => type == typeof(QuotedDocumentScalar);

		// The converter is registered on the serializer only; reading never produces this type.
		public object? ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer) =>
			throw new NotSupportedException("This converter only writes values.");

		public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer) =>
			emitter.Emit(new Scalar(null, null, ((QuotedDocumentScalar)value!).Text, ScalarStyle.DoubleQuoted, false, true));
	}

	/// <summary>
	/// Compares objects by reference. ReferenceEqualityComparer is not available on .NET Standard.
	/// </summary>
	private sealed class ReferenceComparer : IEqualityComparer<object>
	{
		public static ReferenceComparer Instance { get; } = new();

		public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);

		public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
	}
}
