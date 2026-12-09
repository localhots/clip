using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Clip.Redactors;
using Clip.Sinks;

namespace Clip.Tests;

public class RedactorTests
{
    private static readonly JsonFormatConfig NestedConfig = new() { FieldsKey = "fields" };

    private static (Logger logger, MemoryStream ms) MakeLogger(
        Action<LoggerConfig> configure, LogLevel minLevel = LogLevel.Trace)
    {
        var ms = new MemoryStream();
        var logger = Logger.Create(c =>
        {
            c.MinimumLevel(minLevel).WriteTo.Json(NestedConfig, ms);
            configure(c);
        });
        return (logger, ms);
    }

    private static JsonDocument[] ReadLines(MemoryStream ms)
    {
        ms.Position = 0;
        var text = Encoding.UTF8.GetString(ms.ToArray());
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l))
            .ToArray();
    }

    private static JsonElement GetFields(JsonDocument doc)
    {
        return doc.RootElement.GetProperty("fields");
    }

    //
    // FieldRedactor
    //

    [Fact]
    public void FieldRedactor_RedactsMatchingField()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Fields("Password"));
        logger.Info("login", new { User = "alice", Password = "s3cret" });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("alice", fields.GetProperty("User").GetString());
        Assert.Equal("***", fields.GetProperty("Password").GetString());
    }

    [Fact]
    public void FieldRedactor_CaseInsensitive()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Fields("password"));
        logger.Info("login", new { Password = "s3cret" });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("***", fields.GetProperty("Password").GetString());
    }

    [Fact]
    public void FieldRedactor_MultipleKeys()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Fields("Password", "Token", "Secret"));
        logger.Info("auth", new { Password = "p", Token = "t", Secret = "s", User = "alice" });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("***", fields.GetProperty("Password").GetString());
        Assert.Equal("***", fields.GetProperty("Token").GetString());
        Assert.Equal("***", fields.GetProperty("Secret").GetString());
        Assert.Equal("alice", fields.GetProperty("User").GetString());
    }

    [Fact]
    public void FieldRedactor_CustomMask()
    {
        var (logger, ms) = MakeLogger(c =>
            c.Redact.With(new FieldRedactor(["Password"], "[REDACTED]")));
        logger.Info("login", new { Password = "s3cret" });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("[REDACTED]", fields.GetProperty("Password").GetString());
    }

    [Fact]
    public void FieldRedactor_NonMatchingFieldsUntouched()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Fields("Password"));
        logger.Info("test", new { User = "alice", Count = 42 });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("alice", fields.GetProperty("User").GetString());
        Assert.Equal(42, fields.GetProperty("Count").GetInt32());
    }

    [Fact]
    public void FieldRedactor_RedactsIntField()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Fields("SSN"));
        logger.Info("test", new { SSN = 123456789 });

        var fields = GetFields(ReadLines(ms)[0]);
        // int field replaced with string "***"
        Assert.Equal("***", fields.GetProperty("SSN").GetString());
    }

    [Fact]
    public void FieldRedactor_RedactsBoolField()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Fields("Secret"));
        logger.Info("test", new { Secret = true });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("***", fields.GetProperty("Secret").GetString());
    }

    [Fact]
    public void FieldRedactor_RedactsDoubleField()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Fields("Balance"));
        logger.Info("test", new { Balance = 1234.56 });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("***", fields.GetProperty("Balance").GetString());
    }

    [Fact]
    public void FieldRedactor_RedactsLongField()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Fields("SSN"));
        logger.Info("test", new { SSN = 123456789L });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("***", fields.GetProperty("SSN").GetString());
    }

    //
    // PatternRedactor
    //

    [Fact]
    public void PatternRedactor_RedactsMatchingValue()
    {
        var (logger, ms) = MakeLogger(c =>
            c.Redact.Pattern(@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", "[EMAIL]"));
        logger.Info("contact", new { Email = "alice@example.com" });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("[EMAIL]", fields.GetProperty("Email").GetString());
    }

    [Fact]
    public void PatternRedactor_PartialReplacement()
    {
        var (logger, ms) = MakeLogger(c =>
            c.Redact.Pattern(@"\d{4}-\d{4}-\d{4}-(\d{4})", "****-****-****-$1"));
        logger.Info("payment", new { Card = "1234-5678-9012-3456" });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("****-****-****-3456", fields.GetProperty("Card").GetString());
    }

    [Fact]
    public void PatternRedactor_SkipsNonStringFields()
    {
        var (logger, ms) = MakeLogger(c =>
            c.Redact.Pattern(@"\d+"));
        logger.Info("test", new { Count = 42, Name = "alice" });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal(42, fields.GetProperty("Count").GetInt32());
        Assert.Equal("alice", fields.GetProperty("Name").GetString());
    }

    [Fact]
    public void PatternRedactor_NoMatchLeavesValueUnchanged()
    {
        var (logger, ms) = MakeLogger(c =>
            c.Redact.Pattern(@"\d{3}-\d{2}-\d{4}", "[SSN]"));
        logger.Info("test", new { Data = "no match here" });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("no match here", fields.GetProperty("Data").GetString());
    }

    [Fact]
    public void PatternRedactor_NullStringField_DoesNotCrash()
    {
        // A null-valued string field must not throw inside the regex matcher.
        var (logger, ms) = MakeLogger(c => c.Redact.Pattern(@"\d+"));
        logger.Info("test", new Field("val", null!));

        Assert.Single(ReadLines(ms));
    }

    [Fact]
    public void PatternRedactor_EmptyReplacement_RemovesMatches()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Pattern(@"\d+", ""));
        logger.Info("test", new { Data = "code-123-end" });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("code--end", fields.GetProperty("Data").GetString());
    }

    [Fact]
    public void PatternRedactor_RegexTimeout_DoesNotCrash()
    {
        // Catastrophic-backtracking pattern. The Redactor's RegexMatchTimeoutException is
        // caught inside Logger's redactor pipeline and surfaced via OnInternalError.
        var (logger, ms) = MakeLogger(c => c.Redact.Pattern(@"(a+)+b"));
        logger.Info("test", new { Data = new string('a', 25) + "c" });

        Assert.Single(ReadLines(ms));
    }

    [Fact]
    public void PatternRedactor_WithPrecompiledRegex()
    {
        var regex = new Regex(@"Bearer\s+\S+", RegexOptions.Compiled);
        var (logger, ms) = MakeLogger(c =>
            c.Redact.Pattern(regex, "Bearer ***"));
        logger.Info("request", new { Auth = "Bearer eyJhbGciOi..." });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("Bearer ***", fields.GetProperty("Auth").GetString());
    }

    //
    // Multiple Redactors
    //

    [Fact]
    public void MultipleRedactors_RunInOrder()
    {
        var (logger, ms) = MakeLogger(c => c
            .Redact.Fields("Token")
            .Redact.Pattern(@"@\S+", "@***"));
        logger.Info("test", new { Token = "abc", Email = "alice@example.com" });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("***", fields.GetProperty("Token").GetString());
        Assert.Equal("alice@***", fields.GetProperty("Email").GetString());
    }

    //
    // Redactor + Enricher
    //

    [Fact]
    public void Redactor_AppliesToEnrichedFields()
    {
        var (logger, ms) = MakeLogger(c => c
            .Enrich.Field("Host", "prod-db-01")
            .Redact.Fields("Host"));
        logger.Info("test");

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("***", fields.GetProperty("Host").GetString());
    }

    [Fact]
    public void Redactor_AppliesToContextFields()
    {
        var (logger, ms) = MakeLogger(c => c
            .Redact.Fields("SessionToken"));
        using (Logger.AddContext(new { SessionToken = "secret-token" }))
        {
            logger.Info("test", new { User = "alice" });
        }

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("***", fields.GetProperty("SessionToken").GetString());
        Assert.Equal("alice", fields.GetProperty("User").GetString());
    }

    //
    // Error handling
    //

    [Fact]
    public void RedactorThatThrows_DoesNotCrash()
    {
        var (logger, ms) = MakeLogger(c => c
            .Redact.With(new BoomRedactor())
            .Redact.Fields("Password"));
        logger.Info("test", new { Password = "secret", User = "alice" });

        var docs = ReadLines(ms);
        Assert.Single(docs);
    }

    //
    // Zero-alloc tier
    //

    [Fact]
    public void ZeroAllocTier_WithRedactor()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Fields("Token"));
        logger.Info("test", new Field("Token", "secret"), new Field("User", "alice"));

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("***", fields.GetProperty("Token").GetString());
        Assert.Equal("alice", fields.GetProperty("User").GetString());
    }

    [Fact]
    public void NoRedactors_BehaviorUnchanged()
    {
        var ms = new MemoryStream();
        var logger = Logger.Create(c => c.WriteTo.Json(NestedConfig, ms));
        logger.Info("test", new { Password = "visible" });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("visible", fields.GetProperty("Password").GetString());
    }

    [Fact]
    public void CustomRedactor_ViaWith()
    {
        var custom = new UpperCaseRedactor();
        var (logger, ms) = MakeLogger(c => c.Redact.With(custom));
        logger.Info("test", new { Name = "alice" });

        var fields = GetFields(ReadLines(ms)[0]);
        Assert.Equal("ALICE", fields.GetProperty("Name").GetString());
    }

    //
    // Exceptions
    //

    private static T Thrown<T>(T exception) where T : Exception
    {
        try
        {
            throw exception;
        }
        catch (T ex)
        {
            return ex;
        }
    }

    private static JsonElement GetError(JsonDocument doc)
    {
        return doc.RootElement.GetProperty("error");
    }

    [Fact]
    public void Exception_PatternRedactsMessage_KeepsTypeAndStack()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Pattern(@"Password=[^;]*", "Password=***"));
        var ex = Thrown(new InvalidOperationException("connect failed: Host=db;Password=hunter2;"));
        logger.Error("db error", ex);

        var error = GetError(ReadLines(ms)[0]);
        Assert.Equal("System.InvalidOperationException", error.GetProperty("type").GetString());
        Assert.Equal("connect failed: Host=db;Password=***;", error.GetProperty("msg").GetString());
        Assert.Equal(ex.StackTrace, error.GetProperty("stack").GetString());
    }

    [Fact]
    public void Exception_ExceptionMessages_MasksMessageIncludingInner()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.ExceptionMessages("[hidden]"));
        var inner = new ArgumentException("inner secret");
        logger.Error("failed", new InvalidOperationException("token abc123 rejected", inner));

        var error = GetError(ReadLines(ms)[0]);
        Assert.Equal("[hidden]", error.GetProperty("msg").GetString());
        Assert.Equal("[hidden]", error.GetProperty("inner").GetProperty("msg").GetString());
    }

    [Fact]
    public void Exception_FieldRedactorOnMessageKey_MasksMessage()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Field(ILogRedactor.ExceptionMessageKey));
        logger.Error("failed", new InvalidOperationException("token abc123 rejected"));

        Assert.Equal("***", GetError(ReadLines(ms)[0]).GetProperty("msg").GetString());
    }

    [Fact]
    public void Exception_FieldRedactor_MasksDataEntryByKey()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Fields("password"));
        var ex = new InvalidOperationException("failed");
        ex.Data["Password"] = "hunter2";
        ex.Data["User"] = "alice";
        logger.Error("failed", ex);

        var data = GetError(ReadLines(ms)[0]).GetProperty("data");
        Assert.Equal("***", data.GetProperty("Password").GetString());
        Assert.Equal("alice", data.GetProperty("User").GetString());
        // The original exception is never modified.
        Assert.Equal("hunter2", ex.Data["Password"]);
    }

    [Fact]
    public void Exception_InnerExceptionRedacted()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Pattern("hunter2"));
        var inner = new ArgumentException("bad password hunter2");
        logger.Error("failed", new InvalidOperationException("outer", inner));

        var error = GetError(ReadLines(ms)[0]);
        Assert.Equal("outer", error.GetProperty("msg").GetString());
        var innerJson = error.GetProperty("inner");
        Assert.Equal("System.ArgumentException", innerJson.GetProperty("type").GetString());
        Assert.Equal("bad password ***", innerJson.GetProperty("msg").GetString());
    }

    [Fact]
    public void Exception_AggregateException_RedactsEveryInnerException()
    {
        var sink = new ListSink();
        var logger = Logger.Create(c => c.Redact.Fields("Password").WriteTo.Sink(sink));
        var first = new InvalidOperationException("first");
        var second = new ArgumentException("second");
        second.Data["Password"] = "hunter2";
        var third = new TimeoutException("third");
        logger.Error("failed", new AggregateException(first, second, third));

        var redacted = Assert.IsType<RedactedException>(sink.Records[0].Exception);
        Assert.Equal(typeof(AggregateException), redacted.OriginalType);
        Assert.Equal(3, redacted.InnerExceptions.Count);
        Assert.Same(first, redacted.InnerExceptions[0]);
        Assert.Same(first, redacted.InnerException);
        var redactedSecond = Assert.IsType<RedactedException>(redacted.InnerExceptions[1]);
        Assert.Equal("***", redactedSecond.Data["Password"]);
        Assert.Same(third, redacted.InnerExceptions[2]);
        Assert.DoesNotContain("hunter2", redacted.ToString());
        Assert.Contains("(Inner Exception #2) System.TimeoutException: third", redacted.ToString());
    }

    [Fact]
    public void Exception_AggregateException_NothingRedacted_SinkGetsOriginalInstance()
    {
        var sink = new ListSink();
        var logger = Logger.Create(c => c.Redact.Fields("Password").WriteTo.Sink(sink));
        var ex = new AggregateException(new InvalidOperationException("a"), new ArgumentException("b"));
        logger.Error("failed", ex);

        Assert.Same(ex, sink.Records[0].Exception);
    }

    [Fact]
    public void Exception_NothingRedacted_SinkGetsOriginalInstance()
    {
        var sink = new ListSink();
        var logger = Logger.Create(c => c.Redact.Pattern("hunter2").WriteTo.Sink(sink));
        var ex = new InvalidOperationException("outer", new ArgumentException("inner"));
        ex.Data["User"] = "alice";
        logger.Error("failed", ex);

        Assert.Same(ex, sink.Records[0].Exception);
    }

    [Fact]
    public void Exception_Redacted_SinkGetsRedactedCopy()
    {
        var sink = new ListSink();
        var logger = Logger.Create(c => c.Redact.Pattern("hunter2").WriteTo.Sink(sink));
        var ex = Thrown(new InvalidOperationException("password hunter2", new ArgumentException("inner")));
        ex.HResult = 42;
        logger.Error("failed", ex);

        var redacted = Assert.IsType<RedactedException>(sink.Records[0].Exception);
        Assert.Equal(typeof(InvalidOperationException), redacted.OriginalType);
        Assert.Equal("password ***", redacted.Message);
        Assert.Equal(ex.StackTrace, redacted.StackTrace);
        Assert.Equal(42, redacted.HResult);
        Assert.Same(ex.InnerException, redacted.InnerException);
        Assert.StartsWith("System.InvalidOperationException: password *** ---> System.ArgumentException: inner",
            redacted.ToString());
        Assert.DoesNotContain("hunter2", redacted.ToString());
    }

    [Fact]
    public void Exception_ZeroAllocTier_Redacted()
    {
        var (logger, ms) = MakeLogger(c => c.Redact.Pattern("hunter2"));
        logger.Error("failed", new InvalidOperationException("password hunter2"), new Field("User", "alice"));

        Assert.Equal("password ***", GetError(ReadLines(ms)[0]).GetProperty("msg").GetString());
    }

    [Fact]
    public void Exception_ConsoleSink_ShowsOriginalTypeName()
    {
        var ms = new MemoryStream();
        var logger = Logger.Create(c => c.Redact.Pattern("hunter2").WriteTo.Console(ms, colors: false));
        logger.Error("failed", new InvalidOperationException("password hunter2"));

        var text = Encoding.UTF8.GetString(ms.ToArray());
        Assert.Contains("System.InvalidOperationException: password ***", text);
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain(nameof(RedactedException), text);
    }

    [Fact]
    public void Exception_RedactorThatThrows_LogsOriginalAndReports()
    {
        var errors = new List<Exception>();
        var sink = new ListSink();
        var logger = Logger.Create(c => c
            .OnInternalError(errors.Add)
            .Redact.With(new BoomRedactor())
            .WriteTo.Sink(sink));
        var ex = new InvalidOperationException("failed");
        logger.Error("failed", ex);

        Assert.Same(ex, sink.Records[0].Exception);
        Assert.NotEmpty(errors);
    }

    [Fact]
    public void Exception_ReadingDataThrows_LogsTypeAndStackOnly()
    {
        var errors = new List<Exception>();
        var sink = new ListSink();
        var logger = Logger.Create(c => c
            .OnInternalError(errors.Add)
            .Redact.Pattern("hunter2")
            .WriteTo.Sink(sink));
        var ex = Thrown(new InvalidOperationException("password hunter2"));
        ex.Data["bad"] = new ThrowingToString();
        logger.Error("failed", ex);

        var redacted = Assert.IsType<RedactedException>(sink.Records[0].Exception);
        Assert.Equal(typeof(InvalidOperationException), redacted.OriginalType);
        Assert.Equal("[exception redaction failed]", redacted.Message);
        Assert.Equal(ex.StackTrace, redacted.StackTrace);
        Assert.Empty(redacted.Data);
        Assert.DoesNotContain("hunter2", redacted.ToString());
        Assert.NotEmpty(errors);
    }

    [Fact]
    public void Exception_RedactedCopy_KeepsSourceAndHelpLink()
    {
        var sink = new ListSink();
        var logger = Logger.Create(c => c.Redact.Pattern("hunter2").WriteTo.Sink(sink));
        var ex = new InvalidOperationException("password hunter2") { Source = "MyApp.Db", HelpLink = "https://example.com/help" };
        logger.Error("failed", ex);

        var redacted = Assert.IsType<RedactedException>(sink.Records[0].Exception);
        Assert.Equal("MyApp.Db", redacted.Source);
        Assert.Equal("https://example.com/help", redacted.HelpLink);
    }

    private class ThrowingToString
    {
        public override string ToString() => throw new InvalidOperationException("ToString failed");
    }

    //
    // Helpers
    //

    private class BoomRedactor : ILogRedactor
    {
        public void Redact(ref Field field)
        {
            throw new InvalidOperationException("boom");
        }
    }

    private class UpperCaseRedactor : ILogRedactor
    {
        public void Redact(ref Field field)
        {
            if (field.Type != FieldType.String) return;
            var value = (string?)field.RefValue;
            if (value is null) return;
            field = new Field(field.Key, value.ToUpperInvariant());
        }
    }
}
