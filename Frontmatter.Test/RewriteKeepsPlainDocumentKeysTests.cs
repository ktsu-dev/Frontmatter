// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Frontmatter.Test;

using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Regression tests for #251: a key the document wrote plain, such as <c>2024:</c>, <c>true:</c> or
/// <c>null:</c>, stays plain when the header is rewritten, so YAML readers still see an integer, a boolean or
/// a null key rather than a string. A string key the caller adds keeps its quoting.
/// </summary>
[TestClass]
public class RewriteKeepsPlainDocumentKeysTests
{
	private const string NestedDocument = "---\ntitle: Releases\nchangelog:\n  2024: First release\n  2025: Second release\n---\nBody\n";

	private const string TopLevelDocument = "---\ntitle: Keys\ntrue: a\nnull: b\n1.0: d\n010: f\n---\nBody\n";

	[TestMethod]
	public void CombineFrontmatter_IdentityOptions_KeepsNestedNumericKeysPlain()
	{
		string result = Frontmatter.CombineFrontmatter(NestedDocument, FrontmatterNaming.AsIs, FrontmatterOrder.AsIs, FrontmatterMergeStrategy.None);

		Assert.AreEqual(NestedDocument, result);
	}

	[TestMethod]
	public void CombineFrontmatter_IdentityOptions_KeepsTopLevelLookalikeKeysPlain()
	{
		string result = Frontmatter.CombineFrontmatter(TopLevelDocument, FrontmatterNaming.AsIs, FrontmatterOrder.AsIs, FrontmatterMergeStrategy.None);

		Assert.AreEqual(TopLevelDocument, result);
	}

	[TestMethod]
	public void ReplaceFrontmatter_UntouchedMapping_KeepsNestedNumericKeysPlain()
	{
		Dictionary<string, object> header = Frontmatter.ExtractFrontmatter(NestedDocument)!;

		string result = Frontmatter.ReplaceFrontmatter(NestedDocument, new() { ["title"] = "Release history", ["changelog"] = header["changelog"] });

		Assert.AreEqual("---\ntitle: Release history\nchangelog:\n  2024: First release\n  2025: Second release\n---\nBody\n", result);
	}

	[TestMethod]
	public void ReplaceFrontmatter_ChangedMapping_KeepsDocumentKeysPlainAndQuotesNewKey()
	{
		Dictionary<string, object> header = Frontmatter.ExtractFrontmatter(NestedDocument)!;
		Dictionary<string, object> changelog = new((Dictionary<string, object>)header["changelog"]) { ["2026"] = "Third release" };

		string result = Frontmatter.ReplaceFrontmatter(NestedDocument, new() { ["title"] = "Releases", ["changelog"] = changelog });

		StringAssert.Contains(result, "\n  2024: First release\n", result);
		StringAssert.Contains(result, "\n  2025: Second release\n", result);
		StringAssert.Contains(result, "\n  \"2026\": Third release\n", result);
	}

	[TestMethod]
	public void ReplaceFrontmatter_UntouchedTopLevelKeys_StayPlain()
	{
		Dictionary<string, object> header = Frontmatter.ExtractFrontmatter(TopLevelDocument)!;
		header["title"] = "Renamed";

		string result = Frontmatter.ReplaceFrontmatter(TopLevelDocument, header);

		Assert.AreEqual("---\ntitle: Renamed\ntrue: a\nnull: b\n1.0: d\n010: f\n---\nBody\n", result);
	}

	[TestMethod]
	public void ReplaceFrontmatter_CallerStringKey_StaysQuoted()
	{
		string result = Frontmatter.ReplaceFrontmatter("---\ntitle: Keys\n---\nBody\n", new() { ["title"] = "Keys", ["2024"] = "a" });

		StringAssert.Contains(result, "\n\"2024\": a\n", result);
	}

	[TestMethod]
	public void CombineFrontmatter_IdentityOptions_KeepsKeysInsideListPlain()
	{
		const string document = "---\ntitle: Keys\nreleases:\n- 2024: a\n  \"2025\": b\n- true: c\n---\nBody\n";

		string result = Frontmatter.CombineFrontmatter(document, FrontmatterNaming.AsIs, FrontmatterOrder.AsIs, FrontmatterMergeStrategy.None);

		Assert.AreEqual(document, result);
	}

	[TestMethod]
	public void CombineFrontmatter_QuotedDocumentKey_StaysQuoted()
	{
		const string document = "---\ntitle: Keys\n\"2024\": a\n---\nBody\n";

		string result = Frontmatter.CombineFrontmatter(document, FrontmatterNaming.AsIs, FrontmatterOrder.AsIs, FrontmatterMergeStrategy.None);

		Assert.AreEqual(document, result);
	}
}
