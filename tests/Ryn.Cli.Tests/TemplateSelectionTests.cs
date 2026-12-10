using FluentAssertions;
using Ryn.Cli.Commands;
using Xunit;

namespace Ryn.Cli.Tests;

/// <summary>
/// The interactive <c>ryn new</c> template picker, driven through in-memory reader/writer pairs (it only runs
/// against a real terminal, so the out-of-process tests in <see cref="NewCommandTests"/> never reach it).
/// Expected templates are passed as enum names because <c>FrontendTemplate</c> is internal and cannot
/// appear in a public test signature.
/// </summary>
public sealed class TemplateSelectionTests
{
    [Theory]
    [InlineData("1\n", nameof(FrontendTemplate.Plain))]
    [InlineData("2\n", nameof(FrontendTemplate.Vite))]
    [InlineData("3\n", nameof(FrontendTemplate.React))]
    [InlineData("4\n", nameof(FrontendTemplate.Vue))]
    [InlineData("5\n", nameof(FrontendTemplate.Svelte))]
    [InlineData("  Svelte  \n", nameof(FrontendTemplate.Svelte))]
    [InlineData("REACT\n", nameof(FrontendTemplate.React))]
    public void Picker_AcceptsMenuNumbersAndNames(string input, string expected)
    {
        Prompt(input, out _).ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("   \n")]
    [InlineData("")]
    public void Picker_EnterOrEndOfInput_SelectsPlain(string input)
    {
        // "" is end of input (a closed stdin): the picker must return the default instead of looping.
        Prompt(input, out _).Should().Be(FrontendTemplate.Plain);
    }

    [Fact]
    public void Picker_RepromptsOnInvalidInput_UntilAValidChoice()
    {
        var template = Prompt("angular\n6\nvue\n", out var output);

        template.Should().Be(FrontendTemplate.Vue);
        CountOf(output, "Enter 1-5 or a template name").Should().Be(2, "each invalid entry re-prompts once");
    }

    [Fact]
    public void Picker_InvalidInputThenEndOfInput_SelectsPlain()
    {
        Prompt("angular\n", out _).Should().Be(FrontendTemplate.Plain);
    }

    private static FrontendTemplate Prompt(string input, out string output)
    {
        using var reader = new StringReader(input);
        using var writer = new StringWriter();
        var template = NewCommand.PromptForTemplate(reader, writer);
        output = writer.ToString();
        return template;
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}
