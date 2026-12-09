using System.Collections;
using System.Text;

namespace Clip;

/// <summary>
/// Copy of a logged exception after redactors changed its message or <see cref="Exception.Data"/>.
/// The logger passes it to sinks in place of the original. It keeps the original stack trace,
/// HResult, Source and HelpLink, and its inner exceptions are redacted copies of the
/// original's. <see cref="Exception.TargetSite"/> is not kept. If redacting fails, the message
/// is replaced with <c>[exception redaction failed]</c> and Data and inner exceptions are dropped.
/// Clip's sinks render it under the original type name; custom sinks should read
/// <see cref="OriginalType"/> instead of <see cref="object.GetType"/>.
/// </summary>
public sealed class RedactedException : Exception
{
    private readonly IDictionary _data;
    private readonly string? _stackTrace;

    internal RedactedException(Type originalType, string message, IDictionary data, string? stackTrace,
        Exception[] innerExceptions, int hResult)
        : base(message, innerExceptions.Length > 0 ? innerExceptions[0] : null)
    {
        OriginalType = originalType;
        InnerExceptions = innerExceptions;
        _data = data;
        _stackTrace = stackTrace;
        HResult = hResult;
    }

    /// <summary>The type of the exception that was redacted.</summary>
    public Type OriginalType { get; }

    /// <summary>
    /// All inner exceptions, redacted. Holds every entry of
    /// <see cref="AggregateException.InnerExceptions"/> when the original was an
    /// <see cref="AggregateException"/>; otherwise at most the single
    /// <see cref="Exception.InnerException"/>.
    /// </summary>
    public IReadOnlyList<Exception> InnerExceptions { get; }

    /// <inheritdoc />
    public override IDictionary Data => _data;

    /// <inheritdoc />
    public override string? StackTrace => _stackTrace;

    /// <summary>
    /// Same layout as <see cref="Exception.ToString"/> (and, for more than one inner exception,
    /// <see cref="AggregateException.ToString"/>), with the original type name.
    /// </summary>
    public override string ToString()
    {
        var sb = new StringBuilder(TypeName(this));
        if (Message.Length > 0) sb.Append(": ").Append(Message);
        if (InnerException != null)
        {
            sb.Append(" ---> ").Append(InnerException.ToString());
            sb.Append(Environment.NewLine).Append("   --- End of inner exception stack trace ---");
        }

        if (_stackTrace != null) sb.Append(Environment.NewLine).Append(_stackTrace);

        for (var i = 1; i < InnerExceptions.Count; i++)
        {
            sb.Append(Environment.NewLine).Append(" ---> (Inner Exception #").Append(i).Append(") ");
            sb.Append(InnerExceptions[i].ToString()).Append("<---").Append(Environment.NewLine);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Number of inner exceptions: all of an <see cref="AggregateException"/>'s or a
    /// <see cref="RedactedException"/>'s, otherwise zero or one.
    /// </summary>
    internal static int InnerCount(Exception ex) => ex switch
    {
        AggregateException a => a.InnerExceptions.Count,
        RedactedException r => r.InnerExceptions.Count,
        _ => ex.InnerException == null ? 0 : 1,
    };

    /// <summary>The inner exception at <paramref name="index"/>, counted as in <see cref="InnerCount"/>.</summary>
    internal static Exception InnerAt(Exception ex, int index) => ex switch
    {
        AggregateException a => a.InnerExceptions[index],
        RedactedException r => r.InnerExceptions[index],
        _ => ex.InnerException!,
    };

    /// <summary>The full name of the exception's type, or of the original type for a redacted copy.</summary>
    internal static string TypeName(Exception ex)
    {
        var type = ex is RedactedException r ? r.OriginalType : ex.GetType();
        return type.FullName ?? type.Name;
    }
}
