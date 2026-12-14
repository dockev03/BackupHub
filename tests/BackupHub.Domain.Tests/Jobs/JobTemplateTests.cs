using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

public sealed class JobTemplateTests
{
    private static readonly TemplateParameter[] RootParameter = [new("root", "/srv")];

    private static JobTemplateInput Input(
        string? name = "Mon modèle",
        TemplateParameter[]? parameters = null,
        JobTemplateDefinition? definition = null) =>
        new(name, null, parameters ?? RootParameter, definition ?? new JobTemplateDefinition([new JobSourceInput("path", "{root}/docs")]));

    [Fact]
    public void AValidTemplate_KeepsItsFields_Trimmed()
    {
        JobTemplate.TryValidate(Input(" Mon modèle ") with { Description = "  une description  " }, out var template, out var errors).Should().BeTrue();

        errors.Should().BeEmpty();
        template!.Name.Should().Be("Mon modèle");
        template.Description.Should().Be("une description");
        template.Parameters.Should().ContainSingle().Which.Should().Be(new TemplateParameter("root", "/srv"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankName_IsRefused(string? name)
    {
        JobTemplate.TryValidate(Input(name), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("name");
    }

    [Fact]
    public void ANameOfMoreThan64Characters_IsRefused()
    {
        JobTemplate.TryValidate(Input(new string('a', 65)), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("name");
    }

    [Fact]
    public void ATemplateWithoutSource_IsRefused()
    {
        JobTemplate.TryValidate(Input(definition: new JobTemplateDefinition([])), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("definition.sources");
    }

    [Theory]
    [InlineData("1root")]
    [InlineData("a-b")]
    [InlineData("")]
    public void AParameterNameThatIsNotAnIdentifier_IsRefused(string name)
    {
        JobTemplate.TryValidate(Input(parameters: [new TemplateParameter(name, null)]), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("parameters");
    }

    [Fact]
    public void DuplicateParameters_AreRefused()
    {
        JobTemplate.TryValidate(Input(parameters: [new("root", null), new("root", "x")]), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("parameters");
    }

    [Fact]
    public void MoreThanTenParameters_AreRefused()
    {
        var many = Enumerable.Range(0, 11).Select(i => new TemplateParameter($"p{i}", null)).ToArray();

        JobTemplate.TryValidate(Input(parameters: many), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("parameters");
    }

    [Fact]
    public void APlaceholderThatIsNotDeclared_IsRefused()
    {
        var definition = new JobTemplateDefinition([new JobSourceInput("path", "{other}/docs")], ["{missing}/tmp"]);

        JobTemplate.TryValidate(Input(definition: definition), out _, out var errors).Should().BeFalse();

        errors["definition"].Single().Should().Contain("other").And.Contain("missing");
    }

    [Fact]
    public void BracesThatAreNotAnIdentifier_AreGlobPatterns_NotPlaceholders()
    {
        var definition = new JobTemplateDefinition([new JobSourceInput("path", "/srv")], ["*.{tmp,log}", "{1}"]);

        JobTemplate.TryValidate(Input(definition: definition, parameters: []), out _, out var errors).Should().BeTrue();

        errors.Should().BeEmpty();
    }

    [Fact]
    public void Expand_ReplacesThePlaceholders_InPathsProjectsAndExclusions()
    {
        var definition = new JobTemplateDefinition(
            [new JobSourceInput("path", "{root}/docs"), new JobSourceInput("compose", null, Project: "{root}")],
            ["{root}/tmp"],
            Schedule: new JobScheduleInput("0 2 * * *", "Europe/Paris", true));

        JobTemplate.TryExpand([new("root", null)], definition, new Dictionary<string, string> { ["root"] = "/data" }, out var expanded, out var errors).Should().BeTrue();

        errors.Should().BeEmpty();
        expanded!.Sources![0]!.Path.Should().Be("/data/docs");
        expanded.Sources[1]!.Project.Should().Be("/data");
        expanded.Excludes.Should().Equal("/data/tmp");
        expanded.Schedule.Should().Be(definition.Schedule);
    }

    [Fact]
    public void Expand_UsesTheDefault_WhenNoValueIsGiven()
    {
        var definition = new JobTemplateDefinition([new JobSourceInput("path", "{root}")]);

        JobTemplate.TryExpand(RootParameter, definition, null, out var expanded, out _).Should().BeTrue();

        expanded!.Sources![0]!.Path.Should().Be("/srv");
    }

    [Fact]
    public void Expand_RefusesAMissingValue_AnUnknownValue_AndAControlCharacter()
    {
        var definition = new JobTemplateDefinition([new JobSourceInput("path", "{root}")]);

        JobTemplate.TryExpand([new("root", null)], definition, new Dictionary<string, string> { ["nope"] = "x" }, out _, out var unknown).Should().BeFalse();
        unknown.Keys.Should().BeEquivalentTo("values.nope", "values.root");

        JobTemplate.TryExpand([new("root", null)], definition, new Dictionary<string, string> { ["root"] = "/a\nb" }, out _, out var control).Should().BeFalse();
        control.Should().ContainKey("values.root");

        JobTemplate.TryExpand([new("root", null)], definition, new Dictionary<string, string> { ["root"] = new string('a', 513) }, out _, out var tooLong).Should().BeFalse();
        tooLong.Should().ContainKey("values.root");
    }

    [Fact]
    public void Expand_DoesNotReplaceInsideAValue_SoAValueCannotInjectAPlaceholder()
    {
        var definition = new JobTemplateDefinition([new JobSourceInput("path", "{a}")]);

        JobTemplate.TryExpand([new("a", null), new("b", "/b")], definition, new Dictionary<string, string> { ["a"] = "{b}" }, out var expanded, out _).Should().BeTrue();

        expanded!.Sources![0]!.Path.Should().Be("{b}");
    }

    [Fact]
    public void TheBuiltInTemplates_AreValid_HaveDistinctIds_AndExpandWithTheirDefaults()
    {
        BuiltInJobTemplates.All.Should().HaveCount(4);
        BuiltInJobTemplates.All.Select(t => t.Id).Should().OnlyHaveUniqueItems();
        BuiltInJobTemplates.All.Select(t => t.Name).Should().OnlyHaveUniqueItems();

        foreach (var builtIn in BuiltInJobTemplates.All)
        {
            JobTemplate.TryValidate(new JobTemplateInput(builtIn.Name, builtIn.Description, [.. builtIn.Parameters], builtIn.Definition), out _, out var errors)
                .Should().BeTrue(builtIn.Key + ": " + string.Join(';', errors.Keys));

            // A parameter without default takes a value, as the person who applies the template does.
            var values = builtIn.Parameters.Where(p => p.DefaultValue is null).ToDictionary(p => p.Name, _ => "value");
            JobTemplate.TryExpand(builtIn.Parameters, builtIn.Definition, values, out var expanded, out _).Should().BeTrue(builtIn.Key);
            JobSettings.TryCreate(builtIn.Name, true, expanded!.Sources, expanded.Excludes, builtIn.Key == "windows-user-profile", out _, out var settingsErrors)
                .Should().BeTrue(builtIn.Key + ": " + string.Join(';', settingsErrors.Keys));
        }
    }

    [Fact]
    public void Find_ReturnsABuiltInTemplate_ByItsId()
    {
        BuiltInJobTemplates.Find(BuiltInJobTemplates.All[0].Id).Should().BeSameAs(BuiltInJobTemplates.All[0]);
        BuiltInJobTemplates.Find(Guid.NewGuid()).Should().BeNull();
    }
}
