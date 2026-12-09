using Clip.OpenTelemetry.Mapping;
using OpenTelemetry.Proto.Common.V1;

namespace Clip.OpenTelemetry.Tests;

public class ExceptionMappingTests
{
    [Fact]
    public void AddsExceptionType()
    {
        var ex = new InvalidOperationException("something broke");
        var attributes = new Google.Protobuf.Collections.RepeatedField<KeyValue>();

        FieldMapper.AddExceptionAttributes(attributes, ex);

        Assert.Contains(attributes, kv => kv.Key == "exception.type"
            && kv.Value.StringValue == "System.InvalidOperationException");
    }

    [Fact]
    public void AddsExceptionMessage()
    {
        var ex = new InvalidOperationException("something broke");
        var attributes = new Google.Protobuf.Collections.RepeatedField<KeyValue>();

        FieldMapper.AddExceptionAttributes(attributes, ex);

        Assert.Contains(attributes, kv => kv.Key == "exception.message"
            && kv.Value.StringValue == "something broke");
    }

    [Fact]
    public void AddsStackTrace_IncludesInnerException()
    {
        Exception ex;
        try
        {
            try { throw new ArgumentException("inner"); }
            catch (Exception inner) { throw new InvalidOperationException("outer", inner); }
        }
        catch (Exception caught) { ex = caught; }

        var attributes = new Google.Protobuf.Collections.RepeatedField<KeyValue>();
        FieldMapper.AddExceptionAttributes(attributes, ex);

        var stacktrace = attributes.First(kv => kv.Key == "exception.stacktrace").Value.StringValue;
        Assert.Contains("outer", stacktrace);
        Assert.Contains("inner", stacktrace);
    }

    [Fact]
    public void RedactedException_MapsOriginalTypeAndRedactedText()
    {
        Exception ex;
        try
        {
            var second = new ArgumentException("second");
            second.Data["Password"] = "hunter2";
            throw new AggregateException(new InvalidOperationException("first hunter2"), second);
        }
        catch (Exception caught) { ex = caught; }

        // Run the exception through a logger with redactors to get what the OTLP sink receives.
        var sink = new Clip.Sinks.ListSink();
        var logger = Logger.Create(c => c
            .Redact.Fields("Password")
            .Redact.Pattern("hunter2")
            .WriteTo.Sink(sink));
        logger.Error("failed", ex);
        var redacted = Assert.IsType<RedactedException>(sink.Records[0].Exception);

        var attributes = new Google.Protobuf.Collections.RepeatedField<KeyValue>();
        FieldMapper.AddExceptionAttributes(attributes, redacted);

        Assert.Equal("System.AggregateException",
            attributes.First(kv => kv.Key == "exception.type").Value.StringValue);
        Assert.DoesNotContain("hunter2", attributes.First(kv => kv.Key == "exception.message").Value.StringValue);

        var stacktrace = attributes.First(kv => kv.Key == "exception.stacktrace").Value.StringValue;
        Assert.StartsWith("System.AggregateException: ", stacktrace);
        Assert.DoesNotContain("hunter2", stacktrace);
        Assert.DoesNotContain(typeof(RedactedException).FullName!, stacktrace);
        Assert.Contains("System.InvalidOperationException: first ***", stacktrace);
        Assert.Contains("(Inner Exception #1) System.ArgumentException: second", stacktrace);
    }
}
