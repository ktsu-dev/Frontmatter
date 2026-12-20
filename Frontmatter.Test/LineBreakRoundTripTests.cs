// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Frontmatter.Test;

using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Regression tests for #204: a string holding a carriage return or NEL must be written so that the next
/// read gets the same string back. YAML turns every line break inside a block scalar into <c>\n</c>.
/// </summary>
[TestClass]
public class LineBreakRoundTripTests
{
	[TestMethod]
	[DataRow("a\r\nb", DisplayName = "CRLF")]
	[DataRow("a\rb", DisplayName = "Lone CR")]
	[DataRow("a\u0085b", DisplayName = "NEL")]
	[DataRow("Line one\r\nLine two\r\n", DisplayName = "Trailing CRLF")]
	public void AddFrontmatter_ValueWithLineBreak_RoundTrips(string value)
	{
		string document = Frontmatter.AddFrontmatter("Body\r\n", new Dictionary<string, object> { ["k"] = value, ["z"] = "1" });

		Assert.AreEqual(value, Frontmatter.ExtractFrontmatter(document)!["k"]);
	}

	[TestMethod]
	[DataRow("a\r\nb", DisplayName = "CRLF")]
	[DataRow("a\rb", DisplayName = "Lone CR")]
	[DataRow("a\u0085b", DisplayName = "NEL")]
	public void AddFrontmatter_KeyWithLineBreak_RoundTrips(string key)
	{
		string document = Frontmatter.AddFrontmatter("Body", new Dictionary<string, object> { [key] = "v" });

		Assert.AreEqual("v", Frontmatter.ExtractFrontmatter(document)![key]);
	}

	[TestMethod]
	public void CombineFrontmatter_QuotedValueWithCrlf_KeepsIt()
	{
		string input = "---\ntitle: T\nnote: \"a\\r\\nb\"\n---\nBody\n";

		string combined = Frontmatter.CombineFrontmatter(input, FrontmatterNaming.AsIs, FrontmatterOrder.AsIs, FrontmatterMergeStrategy.None);

		Assert.AreEqual("a\r\nb", Frontmatter.ExtractFrontmatter(combined)!["note"]);
	}

	[TestMethod]
	public void SerializeYamlObject_MultiLineValueWithLfOnly_IsNotQuoted()
	{
		string yaml = YamlSerializer.SerializeYamlObject(new Dictionary<string, object> { ["k"] = "a\nb" });

		Assert.IsFalse(yaml.Contains('"'), yaml);
	}

	/// <summary>
	/// #265: YamlDotNet writes U+2028 and U+2029 raw inside a block scalar, but a YAML 1.2 reader such as js-yaml
	/// does not take them for line breaks, so it reads the next line's indentation into the value.
	/// </summary>
	[TestMethod]
	[DataRow("Part one\u2028Part two", "\"Part one\\LPart two\"", DisplayName = "LS")]
	[DataRow("Part one\u2029Part two", "\"Part one\\PPart two\"", DisplayName = "PS")]
	[DataRow("a\u2028b\nc", "\"a\\Lb\\nc\"", DisplayName = "LS and LF")]
	[DataRow("a\nb\u2029c", "\"a\\nb\\Pc\"", DisplayName = "LF and PS")]
	public void AddFrontmatter_ValueWithLineOrParagraphSeparator_IsDoubleQuoted(string value, string expected)
	{
		string document = Frontmatter.AddFrontmatter("Body\n", new Dictionary<string, object> { ["title"] = value });

		Assert.AreEqual($"---\ntitle: {expected}\n---\nBody\n", document);
		Assert.AreEqual(value, Frontmatter.ExtractFrontmatter(document)!["title"]);
	}

	[TestMethod]
	[DataRow("Part one\u2028Part two", "\"Part one\\LPart two\"", DisplayName = "LS")]
	[DataRow("Part one\u2029Part two", "\"Part one\\PPart two\"", DisplayName = "PS")]
	[DataRow("a\u2028b\nc", "\"a\\Lb\\nc\"", DisplayName = "LS and LF")]
	public void ReplaceFrontmatter_ValueWithLineOrParagraphSeparator_IsDoubleQuoted(string value, string expected)
	{
		string document = Frontmatter.ReplaceFrontmatter("---\ntitle: Old\n---\nBody\n", new Dictionary<string, object> { ["title"] = value });

		Assert.AreEqual($"---\ntitle: {expected}\n---\nBody\n", document);
		Assert.AreEqual(value, Frontmatter.ExtractFrontmatter(document)!["title"]);
	}

	[TestMethod]
	[DataRow("\"Part one\\LPart two\"", "Part one\u2028Part two", DisplayName = "LS")]
	[DataRow("\"Part one\\PPart two\"", "Part one\u2029Part two", DisplayName = "PS")]
	public void CombineFrontmatter_EscapedLineOrParagraphSeparator_StaysEscaped(string written, string value)
	{
		string input = $"---\ntitle: {written}\n---\nBody\n";

		string combined = Frontmatter.CombineFrontmatter(input, FrontmatterNaming.AsIs, FrontmatterOrder.AsIs, FrontmatterMergeStrategy.None);

		Assert.AreEqual(input, combined);
		Assert.AreEqual(value, Frontmatter.ExtractFrontmatter(combined)!["title"]);
	}
}
