// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Frontmatter.Test;

using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Regression tests for #263: rewriting a header keeps the quotes of a nested string inside a mapping or list
/// the caller did not change, when YAML 1.1 readers such as Jekyll and PyYAML would read it plain as a boolean
/// or number. Companion to <see cref="RewriteKeepsNestedDocumentValuesTests"/>, which covers changed mappings.
/// </summary>
[TestClass]
public class RewriteKeepsUntouchedNestedQuotesTests
{
	private const string Document = "---\ntitle: Hello\nflags:\n  draft: 'no'\n  comments: \"off\"\ntags:\n- 'yes'\n- news\n---\nBody\n";

	[TestMethod]
	public void ReplaceFrontmatter_ChangingATopLevelKey_KeepsQuotedNestedStringsQuoted()
	{
		Dictionary<string, object> frontmatter = Frontmatter.ExtractFrontmatter(Document)!;
		frontmatter["title"] = "Hello again";

		string result = Frontmatter.ReplaceFrontmatter(Document, frontmatter);

		Assert.AreEqual("---\ntitle: Hello again\nflags:\n  draft: \"no\"\n  comments: \"off\"\ntags:\n- \"yes\"\n- news\n---\nBody\n", result);
	}

	[TestMethod]
	public void CombineFrontmatter_IdentityOptions_KeepsQuotedNestedStringsQuoted()
	{
		string result = Frontmatter.CombineFrontmatter(Document, FrontmatterNaming.AsIs, FrontmatterOrder.AsIs, FrontmatterMergeStrategy.None);

		Assert.AreEqual("---\ntitle: Hello\nflags:\n  draft: \"no\"\n  comments: \"off\"\ntags:\n- \"yes\"\n- news\n---\nBody\n", result);
	}

	[TestMethod]
	public void ReplaceFrontmatter_UntouchedPlainNestedLookalikes_StayPlain()
	{
		const string document = "---\ntitle: Hello\nflags:\n  draft: no\n  comments: 'off'\ntags: [yes, 'on']\n---\nBody\n";
		Dictionary<string, object> frontmatter = Frontmatter.ExtractFrontmatter(document)!;
		frontmatter["title"] = "Hello again";

		string result = Frontmatter.ReplaceFrontmatter(document, frontmatter);

		Assert.AreEqual("---\ntitle: Hello again\nflags:\n  draft: no\n  comments: \"off\"\ntags:\n- yes\n- \"on\"\n---\nBody\n", result);
	}

	[TestMethod]
	public void CombineFrontmatter_DeeplyNestedQuotedLookalike_KeepsItsQuotes()
	{
		const string document = "---\nsite:\n  build:\n    drafts: 'no'\n    at: '12:30'\n  menus:\n  - name: Home\n    hidden: 'yes'\n---\nBody\n";

		string result = Frontmatter.CombineFrontmatter(document, FrontmatterNaming.AsIs, FrontmatterOrder.AsIs, FrontmatterMergeStrategy.None);

		Assert.AreEqual("---\nsite:\n  build:\n    drafts: \"no\"\n    at: \"12:30\"\n  menus:\n  - name: Home\n    hidden: \"yes\"\n---\nBody\n", result);
	}

	[TestMethod]
	public void ReplaceFrontmatter_QuotedNestedStringThatNeedsNoQuoting_IsWrittenAsBefore()
	{
		const string document = "---\ntitle: Hello\nflags:\n  label: 'plain text'\n---\nBody\n";
		Dictionary<string, object> frontmatter = Frontmatter.ExtractFrontmatter(document)!;
		frontmatter["title"] = "Hello again";

		string result = Frontmatter.ReplaceFrontmatter(document, frontmatter);

		Assert.AreEqual("---\ntitle: Hello again\nflags:\n  label: plain text\n---\nBody\n", result);
	}
}
