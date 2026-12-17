using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace CloudVault.Core.Google.Logging;

/// <summary>
/// Wraps any sink so no secret can reach it (spec 22): redacts the message template, every string property value,
/// nested structures, properties whose name looks sensitive, and exception text.
/// </summary>
public sealed class RedactingSink(ILogEventSink inner) : ILogEventSink, IDisposable
{
    public void Dispose() => (inner as IDisposable)?.Dispose();

    private static readonly MessageTemplateParser Parser = new();

    public void Emit(LogEvent e)
    {
        var template = SecretRedactor.Redact(e.MessageTemplate.Text);
        var props = e.Properties.Select(kv => new LogEventProperty(kv.Key,
            SecretRedactor.IsSensitiveKey(kv.Key) ? new ScalarValue(SecretRedactor.Mask) : Clean(kv.Value)));
        Exception? ex = e.Exception is null ? null : new RedactedException(e.Exception);
        inner.Emit(new LogEvent(e.Timestamp, e.Level, ex, Parser.Parse(template), props));
    }

    private static LogEventPropertyValue Clean(LogEventPropertyValue v) => v switch
    {
        ScalarValue { Value: string s } => new ScalarValue(SecretRedactor.Redact(s)),
        ScalarValue { Value: null } => v,
        ScalarValue sv when sv.Value is not (bool or int or long or double or decimal or Guid or DateTime or DateTimeOffset or TimeSpan or char) => new ScalarValue(SecretRedactor.Redact(sv.Value!.ToString())),
        StructureValue sv => new StructureValue(sv.Properties.Select(p => new LogEventProperty(p.Name, SecretRedactor.IsSensitiveKey(p.Name) ? new ScalarValue(SecretRedactor.Mask) : Clean(p.Value))), sv.TypeTag),
        SequenceValue seq => new SequenceValue(seq.Elements.Select(Clean)),
        DictionaryValue d => new DictionaryValue(d.Elements.Select(kv => new KeyValuePair<ScalarValue, LogEventPropertyValue>(kv.Key,
            kv.Key.Value is string k && SecretRedactor.IsSensitiveKey(k) ? new ScalarValue(SecretRedactor.Mask) : Clean(kv.Value)))),
        _ => v,
    };

    /// <summary>Keeps the exception type and (redacted) message/stack but drops anything that could carry a secret in its data.</summary>
    private sealed class RedactedException(Exception original) : Exception(SecretRedactor.Redact(original.Message))
    {
        public override string? StackTrace => SecretRedactor.Redact(original.StackTrace);
        public override string ToString() => SecretRedactor.Redact(original.GetType().FullName + ": " + original.Message + Environment.NewLine + original.StackTrace);
    }
}
