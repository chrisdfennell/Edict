using Edict.Data;

namespace Edict.Data.Tests;

public class SearchTextTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!!")]
    [InlineData("*")]
    public void No_searchable_terms_yields_no_expression(string? input)
    {
        Assert.Null(SearchText.BuildMatchExpression(input));
    }

    [Fact]
    public void A_single_term_is_quoted_and_prefix_matched()
    {
        Assert.Equal("\"netlogon\"*", SearchText.BuildMatchExpression("netlogon"));
    }

    [Fact]
    public void Only_the_last_term_is_prefix_matched()
    {
        // Widening every term would make an already-typed word match things the
        // operator did not ask for.
        Assert.Equal("\"remote\" \"desk\"*", SearchText.BuildMatchExpression("remote desk"));
    }

    [Theory]
    [InlineData("password AND policy", "\"password\" \"AND\" \"policy\"*")]
    [InlineData("NOT this", "\"NOT\" \"this\"*")]
    [InlineData("say \"hello\"", "\"say\" \"hello\"*")]
    [InlineData("a^b:c", "\"a\" \"b\" \"c\"*")]
    [InlineData("(paren)", "\"paren\"*")]
    public void Fts_syntax_in_operator_input_is_treated_as_text(string input, string expected)
    {
        // Operator input must never reach FTS5 as syntax: it should search for those
        // characters, not error and not silently mean something else.
        Assert.Equal(expected, SearchText.BuildMatchExpression(input));
    }

    [Fact]
    public void Registry_paths_split_into_terms()
    {
        Assert.Equal(
            "\"Software\" \"Policies\" \"Microsoft\"*",
            SearchText.BuildMatchExpression(@"Software\Policies\Microsoft"));
    }

    [Fact]
    public void Term_count_is_capped()
    {
        var input = string.Join(' ', Enumerable.Range(0, 40).Select(i => $"term{i}"));

        var expression = SearchText.BuildMatchExpression(input);

        Assert.NotNull(expression);
        Assert.Equal(16, expression.Split(' ').Length);
    }

    [Theory]
    [InlineData("NoEncryptOnMove", new[] { "No", "Encrypt", "On", "Move" })]
    [InlineData("TS_AUTOSUBSCRIPTION_NAME", new[] { "TS", "AUTOSUBSCRIPTION", "NAME" })]
    [InlineData("HTTPSOnly", new[] { "HTTPS", "Only" })]
    [InlineData("Simple", new[] { "Simple" })]
    [InlineData("Win32Interop", new[] { "Win32", "Interop" })]
    public void Identifiers_split_into_words(string input, string[] expected)
    {
        Assert.Equal(expected, SearchText.SplitIdentifier(input));
    }

    [Fact]
    public void Keywords_make_identifier_parts_findable()
    {
        var keywords = SearchText.BuildKeywords(
            "NoEncryptOnMove",
            "NoEncryptOnMove",
            @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer");

        // "encrypt" is not a token of "NoEncryptOnMove" to the FTS tokenizer, so
        // without this the setting is unfindable by the obvious search term.
        Assert.Contains("Encrypt", keywords, StringComparison.Ordinal);
        Assert.Contains("Move", keywords, StringComparison.Ordinal);
        Assert.Contains("Explorer", keywords, StringComparison.Ordinal);
    }

    [Fact]
    public void Keywords_include_identifiers_contributed_by_elements()
    {
        // AutoPlay's "Turn off AutoPlay" writes nothing under its own value name —
        // NoDriveTypeAutoRun belongs to an element. Without element identifiers,
        // searching for a registry value seen on a real machine finds nothing.
        var keywords = SearchText.BuildKeywords(
            "Autorun",
            valueName: null,
            @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer",
            ["NoDriveTypeAutoRun", @"Software\Policies\Elsewhere"]);

        Assert.Contains("NoDriveTypeAutoRun", keywords, StringComparison.Ordinal);
        Assert.Contains("Drive", keywords, StringComparison.Ordinal);
        Assert.Contains("Elsewhere", keywords, StringComparison.Ordinal);
    }

    [Fact]
    public void Keywords_tolerate_null_element_identifiers()
    {
        var keywords = SearchText.BuildKeywords("Name", null, @"Key\Leaf", [null, "Real"]);

        Assert.Contains("Real", keywords, StringComparison.Ordinal);
    }

    [Fact]
    public void Keywords_do_not_repeat_themselves()
    {
        // Name and valueName are frequently identical.
        var keywords = SearchText.BuildKeywords("SameName", "SameName", @"Key\SameName");

        var occurrences = keywords.Split(' ').Count(w => w == "SameName");
        Assert.Equal(1, occurrences);
    }
}
