using BackupHub.Domain.Notifications;

namespace BackupHub.Domain.Tests.Notifications;

public sealed class MessageTemplateTests
{
    [Fact]
    public void AnEmailTemplate_NeedsASubject_AnHtmlBody_AndAText()
    {
        MessageTemplate.TryValidate(TemplateKind.Email, new MessageTemplateInput(" ", null, ""), out var template, out var errors).Should().BeFalse();

        template.Should().BeNull();
        errors.Keys.Should().BeEquivalentTo("subject", "html", "text");
    }

    [Fact]
    public void AValidEmailTemplate_KeepsItsThreeFields()
    {
        MessageTemplate.TryValidate(TemplateKind.Email, new MessageTemplateInput("{{ subject }}", "<p>{{ intro }}</p>", "{{ intro }}"), out var template, out var errors).Should().BeTrue();

        errors.Should().BeEmpty();
        template.Should().Be(new ValidTemplate("{{ subject }}", "<p>{{ intro }}</p>", "{{ intro }}"));
    }

    [Fact]
    public void ASubject_IsOneLine()
    {
        MessageTemplate.TryValidate(TemplateKind.Email, new MessageTemplateInput("a\nBcc: x@example.test", "<p></p>", "x"), out _, out var errors).Should().BeFalse();

        errors.Keys.Should().Equal("subject");
    }

    [Fact]
    public void AChatTemplate_HasOnlyAText()
    {
        MessageTemplate.TryValidate(TemplateKind.Text, new MessageTemplateInput("s", "<p></p>", "{{ title }}"), out _, out var errors).Should().BeFalse();
        errors.Keys.Should().BeEquivalentTo("subject", "html");

        MessageTemplate.TryValidate(TemplateKind.Text, new MessageTemplateInput(null, null, "{{ title }}"), out var template, out _).Should().BeTrue();
        template.Should().Be(new ValidTemplate(null, null, "{{ title }}"));
    }

    [Theory]
    [InlineData(MessageTemplate.SubjectMaxLength + 1, 10, 10, "subject")]
    [InlineData(10, MessageTemplate.HtmlMaxLength + 1, 10, "html")]
    [InlineData(10, 10, MessageTemplate.TextMaxLength + 1, "text")]
    public void TheSizes_AreBounded(int subject, int html, int text, string field)
    {
        MessageTemplate.TryValidate(TemplateKind.Email, new MessageTemplateInput(new string('s', subject), new string('h', html), new string('t', text)), out _, out var errors).Should().BeFalse();

        errors.Keys.Should().Equal(field);
    }

    [Fact]
    public void TheLanguages_AndTheKinds_AreClosedLists()
    {
        MessageTemplate.IsLocale("fr").Should().BeTrue();
        MessageTemplate.IsLocale("en").Should().BeTrue();
        MessageTemplate.IsLocale("de").Should().BeFalse();
        MessageTemplate.IsLocale(null).Should().BeFalse();
        MessageTemplate.TryParseKind("email", out var email).Should().BeTrue();
        email.Should().Be(TemplateKind.Email);
        MessageTemplate.TryParseKind("text", out var text).Should().BeTrue();
        text.Should().Be(TemplateKind.Text);
        MessageTemplate.TryParseKind("webhook", out _).Should().BeFalse();
        MessageTemplate.KindName(TemplateKind.Text).Should().Be("text");
    }

    [Fact]
    public void ATemplate_InAnUnknownLanguage_CannotBeCreated()
    {
        var valid = new ValidTemplate(null, null, "x");

        var create = () => MessageTemplate.Create(Guid.NewGuid(), NotificationEvent.RunFailed, "de", TemplateKind.Text, valid, DateTimeOffset.UtcNow);

        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Applying_ReplacesTheSource_AndTheDate()
    {
        var created = MessageTemplate.Create(Guid.NewGuid(), NotificationEvent.RunFailed, "en", TemplateKind.Text, new ValidTemplate(null, null, "a"), DateTimeOffset.UnixEpoch);

        created.Apply(new ValidTemplate(null, null, "b"), DateTimeOffset.UnixEpoch.AddDays(1));

        created.Text.Should().Be("b");
        created.UpdatedAt.Should().Be(DateTimeOffset.UnixEpoch.AddDays(1));
        created.Locale.Should().Be("en");
    }

    [Fact]
    public void EveryEvent_HasTemplates()
    {
        MessageTemplate.Events.Should().Contain(NotificationEvent.Test).And.Contain(NotificationEvent.Recovered).And.HaveCount(Enum.GetValues<NotificationEvent>().Length);
    }
}
