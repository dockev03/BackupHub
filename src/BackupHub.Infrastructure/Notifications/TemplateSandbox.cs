using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using Fluid;
using Fluid.Ast;
using Fluid.Values;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>
/// Parses and renders the notification templates, the default ones and those of the administrators (W03, S13), with
/// Fluid closed down to what a message needs:
/// <list type="bullet">
/// <item>the templates see only <see cref="MailView"/>, <see cref="MailRow"/> and <see cref="TemplateItem"/>, all made of
/// strings and lists; any other member reads as empty;</item>
/// <item>no tag reads another template or a file (<c>include</c>, <c>render</c>), none builds text outside the bounded
/// output (<c>capture</c>, <c>liquid</c>); no range <c>(a..b)</c>, which Fluid would build in full;</item>
/// <item>no <c>raw</c> filter: in HTML every value is escaped, whatever the job's name or the agent's error says;</item>
/// <item>the steps, the size of a filter's result and the size of the output are bounded.</item>
/// </list>
/// </summary>
internal static class TemplateSandbox
{
    /// <summary>Statements run by one rendering; the default e-mail takes about a hundred for twenty rows.</summary>
    public const int MaxSteps = 20_000;

    public const int MaxOutputLength = 256 * 1024;

    /// <summary>The longest string, and the longest list, a filter may give.</summary>
    public const int MaxValueLength = 64 * 1024;

    private static readonly string[] RemovedTags = ["include", "render", "capture", "liquid", "macro", "from"];

    private static readonly FluidParser Parser = CreateParser();

    public static readonly TemplateOptions Options = CreateOptions();

    /// <returns>Null, or why the source is refused (a short English sentence with the position, for the administrator).</returns>
    public static string? TryParse(string source, out IFluidTemplate? template)
    {
        ArgumentNullException.ThrowIfNull(source);
        template = null;
        if (!Parser.TryParse(source, out var parsed, out var error))
        {
            return error;
        }

        var refusal = new Refusals();
        refusal.VisitTemplate(parsed);
        if (refusal.Reason is { } reason)
        {
            return reason;
        }

        template = parsed;
        return null;
    }

    /// <exception cref="TemplateRenderException">The template failed or went past a bound.</exception>
    public static async Task<string> RenderAsync(IFluidTemplate template, MailView view, TextEncoder encoder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(template);
        cancellationToken.ThrowIfCancellationRequested();
        var context = new TemplateContext(view, Options);
        using var writer = new BoundedWriter(MaxOutputLength);
        try
        {
            await template.RenderAsync(writer, encoder, context);
        }
        catch (TemplateRenderException)
        {
            throw;
        }
        catch (InvalidOperationException exception)
        {
            // Fluid's bound on the steps and on the nesting.
            throw new TemplateRenderException("The template takes too many steps.", exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            throw new TemplateRenderException("The template cannot be rendered: " + exception.Message, exception);
        }

        return writer.ToString();
    }

    private static FluidParser CreateParser()
    {
        var parser = new FluidParser();
        foreach (var tag in RemovedTags)
        {
            parser.RegisteredTags.Remove(tag);
        }

        return parser;
    }

    private static TemplateOptions CreateOptions()
    {
        var options = new TemplateOptions
        {
            MaxSteps = MaxSteps,
            MaxRecursion = 16,
            // An unknown filter is a mistake to show, not a value to pass through.
            StrictFilters = true,
            CultureInfo = CultureInfo.InvariantCulture,
            TimeZone = TimeZoneInfo.Utc,
        };
        options.MemberAccessStrategy.MemberNameStrategy = MemberNameStrategies.CamelCase;
        options.MemberAccessStrategy.Register<MailView>();
        options.MemberAccessStrategy.Register<MailRow>();
        options.MemberAccessStrategy.Register<TemplateItem>();
        options.Filters.Remove("raw");
        foreach (var (name, filter) in options.Filters.ToList())
        {
            options.Filters.AddFilter(name, async (input, arguments, context) => Bounded(await filter(input, arguments, context)));
        }

        return options;
    }

    private static FluidValue Bounded(FluidValue value) => value switch
    {
        StringValue text when text.ToStringValue().Length > MaxValueLength => throw new TemplateRenderException("A value of the template is too long."),
        ArrayValue list when list.Values.Count > MaxValueLength => throw new TemplateRenderException("A list of the template is too long."),
        _ => value,
    };

    /// <summary>What the parser accepts and the sandbox does not.</summary>
    private sealed class Refusals : AstVisitor
    {
        public string? Reason { get; private set; }

        protected override Expression VisitRangeExpression(RangeExpression rangeExpression)
        {
            Reason ??= "Ranges (a..b) are not allowed: loop over items or rows.";
            return base.VisitRangeExpression(rangeExpression);
        }

        protected override Expression VisitFilterExpression(FilterExpression filterExpression)
        {
            if (string.Equals(filterExpression.Name, "raw", StringComparison.Ordinal))
            {
                Reason ??= "The raw filter is not allowed: every value is escaped.";
            }

            return base.VisitFilterExpression(filterExpression);
        }
    }

    /// <summary>A string writer that stops at <c>maxLength</c> characters.</summary>
    private sealed class BoundedWriter(int maxLength) : StringWriter(CultureInfo.InvariantCulture)
    {
        public override void Write(char value)
        {
            Check(1);
            base.Write(value);
        }

        public override void Write(string? value)
        {
            Check(value?.Length ?? 0);
            base.Write(value);
        }

        public override void Write(char[] buffer, int index, int count)
        {
            Check(count);
            base.Write(buffer, index, count);
        }

        public override void Write(ReadOnlySpan<char> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override void Write(StringBuilder? value)
        {
            Check(value?.Length ?? 0);
            base.Write(value);
        }

        private void Check(int added)
        {
            if (GetStringBuilder().Length + added > maxLength)
            {
                throw new TemplateRenderException("The message written by the template is too long.");
            }
        }
    }
}

/// <summary>A template failed or went past a bound of <see cref="TemplateSandbox"/>. The message never quotes the source.</summary>
internal sealed class TemplateRenderException : Exception
{
    public TemplateRenderException(string message)
        : base(message)
    {
    }

    public TemplateRenderException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
