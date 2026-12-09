namespace Clip;

/// <summary>
/// Redacts a single field value. Called for each field after filtering and deduplication.
/// To redact, assign a new value: <c>field = new Field(field.Key, "***")</c>.
/// If the field should not be redacted, leave it unchanged.
/// Redactors also see the text of a logged exception, its inner exceptions included:
/// the message as a string field keyed <see cref="ExceptionMessageKey"/>, and each
/// <see cref="Exception.Data"/> entry as a string field keyed by the entry's key.
/// When any of that changes, sinks receive a <see cref="RedactedException"/> in place
/// of the original. Exception type names and stack traces are not redacted.
/// Implementations must be thread-safe.
/// </summary>
public interface ILogRedactor
{
    /// <summary>Field key under which a logged exception's message is passed to <see cref="Redact"/>.</summary>
    public const string ExceptionMessageKey = "exception.message";

    void Redact(ref Field field);
}
