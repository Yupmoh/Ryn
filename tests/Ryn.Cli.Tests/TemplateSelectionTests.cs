using FluentAssertions;
using Ryn.Cli.Commands;
using Xunit;

namespace Ryn.Cli.Tests;

/// <summary>
/// Unit tests for <c>ryn new</c>'s template selection helpers (internal, exercised via
/// InternalsVisibleTo). The end-to-end flag behavior is covered out-of-process in
/// <see cref="NewCommandTests"/>; these pin the pure parsing/mapping rules the picker and the
/// <c>--template</c> flag share. Expected templates are passed as enum names (strings) because
/// <c>FrontendTemplate</c> is internal and cannot appear in public test signatures.
/// </summary>
public sealed class TemplateSelectionTests
{
    [Theory]
    [InlineData("plain", nameof(Ryn.Cli.Commands.FrontendTemplate.Plain))]
    [InlineData("vite", nameof(Ryn.Cli.Commands.FrontendTemplate.Vite))]
    [InlineData("react", nameof(Ryn.Cli.Commands.FrontendTemplate.React))]
    [InlineData("vue", nameof(Ryn.Cli.Commands.FrontendTemplate.Vue))]
    [InlineData("svelte", nameof(Ryn.Cli.Commands.FrontendTemplate.Svelte))]
    [InlineData("React", nameof(Ryn.Cli.Commands.FrontendTemplate.React))]
    [InlineData("SVELTE", nameof(Ryn.Cli.Commands.FrontendTemplate.Svelte))]
    public void TryParseTemplateName_AcceptsKnownNamesCaseInsensitively(string value, string expected)
    {
        NewCommand.TryParseTemplateName(value, out var template).Should().BeTrue();
        template.ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData("angular")]
    [InlineData("")]
    [InlineData("react ")] // no trimming: Execute never hands a padded value to the parser
    [InlineData("--vite")]
    public void TryParseTemplateName_RejectsUnknownNames(string value)
    {
        NewCommand.TryParseTemplateName(value, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("1", nameof(Ryn.Cli.Commands.FrontendTemplate.Plain))]
    [InlineData("2", nameof(Ryn.Cli.Commands.FrontendTemplate.Vite))]
    [InlineData("3", nameof(Ryn.Cli.Commands.FrontendTemplate.React))]
    [InlineData("4", nameof(Ryn.Cli.Commands.FrontendTemplate.Vue))]
    [InlineData("5", nameof(Ryn.Cli.Commands.FrontendTemplate.Svelte))]
    [InlineData("react", nameof(Ryn.Cli.Commands.FrontendTemplate.React))]
    [InlineData("Vue", nameof(Ryn.Cli.Commands.FrontendTemplate.Vue))]
    public void TryResolveTemplateChoice_MapsMenuNumbersAndNames(string input, string expected)
    {
        NewCommand.TryResolveTemplateChoice(input, out var template).Should().BeTrue();
        template.ToString().Should().Be(expected);
    }

    [Fact]
    public void TryResolveTemplateChoice_RejectsOutOfRangeNumbersAndUnknownNames()
    {
        NewCommand.TryResolveTemplateChoice("0", out _).Should().BeFalse();
        NewCommand.TryResolveTemplateChoice("6", out _).Should().BeFalse();
        NewCommand.TryResolveTemplateChoice("angular", out _).Should().BeFalse();
    }

    [Fact]
    public void DescribeTemplate_NamesEveryTemplate()
    {
        NewCommand.DescribeTemplate(Ryn.Cli.Commands.FrontendTemplate.Plain).Should().Contain("HTML");
        NewCommand.DescribeTemplate(Ryn.Cli.Commands.FrontendTemplate.Vite).Should().Be("Vite");
        NewCommand.DescribeTemplate(Ryn.Cli.Commands.FrontendTemplate.React).Should().Be("React");
        NewCommand.DescribeTemplate(Ryn.Cli.Commands.FrontendTemplate.Vue).Should().Be("Vue");
        NewCommand.DescribeTemplate(Ryn.Cli.Commands.FrontendTemplate.Svelte).Should().Be("Svelte");
    }
}
