using System.Collections;
using System.Collections.Specialized;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Clip.Context;
using Clip.Enrichers;
using Clip.Fields;
using Clip.Sinks;

namespace Clip;

/// <summary>
/// The concrete logger. Implements both <see cref="ILogger"/> (ergonomic, reflection-based)
/// and <see cref="IZeroLogger"/> (zero-allocation, <see cref="Field"/>-based) interfaces.
/// Create via <see cref="Create"/>; register as a singleton.
/// </summary>
public sealed class Logger : ILogger, IZeroLogger
{
    private readonly SinkEntry[] _sinks;
    private readonly EnricherEntry[]? _enrichers;
    private readonly ILogRedactor[]? _redactors;
    private readonly ILogFilter[]? _filters;
    private readonly Action<Exception>? _onInternalError;
    private readonly TimeSpan _fatalFlushTimeout;

    // Per-thread reentry guard. A log call made from inside a sink, enricher, filter,
    // or redactor (e.g. via a property's ToString that itself logs) returns silently
    // instead of recursing. This is a class-level static rather than per-instance so
    // that two interacting Logger instances on the same thread can't ping-pong either.
    [ThreadStatic]
    private static bool _inLogCall;

    /// <summary>The global minimum log level. Calls below this level are no-ops.</summary>
    public LogLevel MinLevel { get; }

    private readonly struct SinkEntry(ILogSink sink, LogLevel minLevel, EnricherEntry[]? enrichers = null)
    {
        public readonly ILogSink Sink = sink;
        public readonly LogLevel MinLevel = minLevel;
        public readonly EnricherEntry[]? Enrichers = enrichers;
    }

    private Logger(LogLevel minLevel, SinkEntry[] sinks, EnricherEntry[]? enrichers, ILogRedactor[]? redactors,
        ILogFilter[]? filters, Action<Exception>? onInternalError, TimeSpan fatalFlushTimeout)
    {
        MinLevel = minLevel;
        _sinks = sinks;
        _enrichers = enrichers;
        _redactors = redactors;
        _filters = filters;
        _onInternalError = onInternalError;
        _fatalFlushTimeout = fatalFlushTimeout;
    }

    /// <summary>
    /// Creates a new <see cref="Logger"/> from a fluent configuration lambda.
    /// </summary>
    /// <param name="configure">
    /// A delegate that configures sinks, enrichers, redactors, and minimum level
    /// via the <see cref="LoggerConfig"/> builder.
    /// </param>
    /// <example>
    /// <code>
    /// var logger = Logger.Create(config => config
    ///     .MinimumLevel(LogLevel.Debug)
    ///     .Enrich.Field("app", "my-service")
    ///     .WriteTo.Console());
    /// </code>
    /// </example>
    public static Logger Create(Action<LoggerConfig> configure)
    {
        var config = new LoggerConfig();
        configure(config);
        var raw = config.WriteTo.Build();
        var sinks = new SinkEntry[raw.Length];
        var onError = config.InternalErrorHandler;
        for (var i = 0; i < raw.Length; i++)
        {
            // BackgroundSink runs the inner sink off-thread, so its drain-loop catches
            // can't reach the Logger's _onInternalError directly — inject it here, after
            // configure() has run, so the user can call .OnInternalError() in any order.
            if (raw[i].Sink is BackgroundSink bg)
                bg.SetErrorHandler(onError);
            sinks[i] = new SinkEntry(raw[i].Sink, raw[i].MinLevel, raw[i].Enrichers);
        }
        return new Logger(config.MinLevel, sinks, config.Enrich.Build(), config.Redact.Build(),
            config.Filter.Build(), onError, config.FatalFlushTimeoutValue);
    }

    private void HandleInternalError(Exception ex)
    {
        if (_onInternalError == null) return;
        try
        {
            _onInternalError(ex);
        }
        catch
        {
            // The handler itself must not crash the logger.
        }
    }


    //
    // Public dynamic-level API for adapters (e.g., MEL integration)
    //

    /// <summary>Returns <c>true</c> if the given level passes the global minimum level filter.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsEnabled(LogLevel level)
    {
        return MinLevel <= level;
    }

    /// <summary>Logs at a dynamic level. Used by framework adapters (e.g., MEL integration).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Log(LogLevel level, string message, ReadOnlySpan<Field> fields, Exception? exception = null)
    {
        LogZeroAlloc(level, message, fields, exception);
    }

    IDisposable ILogger.AddContext(object fields)
    {
        return AddContext(fields);
    }

    IDisposable IZeroLogger.AddContext(params ReadOnlySpan<Field> fields)
    {
        return AddContext(fields);
    }

    public static ContextScope AddContext(object fields)
    {
        var list = FieldListPool.Rent();
        try
        {
            FieldExtractor.ExtractInto(fields, list);
            return LogScope.Push(CollectionsMarshal.AsSpan(list));
        }
        finally
        {
            FieldListPool.Return(list);
        }
    }

    [OverloadResolutionPriority(1)]
    public static ContextScope AddContext(params ReadOnlySpan<Field> fields)
    {
        return LogScope.Push(fields);
    }

    /// <summary>
    /// Suppresses all log calls made on the current async flow until the returned
    /// scope is disposed. Used to break feedback loops when emitting logs would
    /// trigger more logs (e.g. an OTLP sink whose own gRPC traffic is instrumented).
    /// </summary>
    public static SuppressionScope SuppressLogging() => LogSuppression.Begin();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Trace(string message, object? fields = null)
    {
        LogErgonomic(LogLevel.Trace, message, fields, null);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Debug(string message, object? fields = null)
    {
        LogErgonomic(LogLevel.Debug, message, fields, null);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Info(string message, object? fields = null)
    {
        LogErgonomic(LogLevel.Info, message, fields, null);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Warning(string message, object? fields = null)
    {
        LogErgonomic(LogLevel.Warning, message, fields, null);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Error(string message, object? fields = null)
    {
        LogErgonomic(LogLevel.Error, message, fields, null);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Error(string message, Exception exception, object? fields = null)
    {
        LogErgonomic(LogLevel.Error, message, fields, exception);
    }

    public void Fatal(string message, object? fields = null)
    {
        // Fatal always logs — never filtered
        var list = FieldListPool.Rent();
        try
        {
            ApplyEnrichers(list, LogLevel.Fatal);
            LogScope.CopyCurrentTo(list);
            if (fields != null) FieldExtractor.ExtractInto(fields, list);
            var span = CollectionsMarshal.AsSpan(list);
            var count = ProcessFields(span);
            WriteTo(LogLevel.Fatal, message, span[..count], null);
        }
        finally
        {
            FieldListPool.Return(list);
        }

        // Bounded flush: a hung sink (unreachable OTLP collector, stuck file system)
        // can't delay process exit past _fatalFlushTimeout. Each sink's own Dispose
        // timeout is its inner cap; this is the outer cap across all of them.
        if (_fatalFlushTimeout > TimeSpan.Zero)
            Task.Run(Dispose).Wait(_fatalFlushTimeout);
        Environment.Exit(1);
    }


    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Trace(string message, params ReadOnlySpan<Field> fields)
    {
        LogZeroAlloc(LogLevel.Trace, message, fields, null);
    }

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Debug(string message, params ReadOnlySpan<Field> fields)
    {
        LogZeroAlloc(LogLevel.Debug, message, fields, null);
    }

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Info(string message, params ReadOnlySpan<Field> fields)
    {
        LogZeroAlloc(LogLevel.Info, message, fields, null);
    }

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Warning(string message, params ReadOnlySpan<Field> fields)
    {
        LogZeroAlloc(LogLevel.Warning, message, fields, null);
    }

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Error(string message, params ReadOnlySpan<Field> fields)
    {
        LogZeroAlloc(LogLevel.Error, message, fields, null);
    }

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Error(string message, Exception exception, params ReadOnlySpan<Field> fields)
    {
        LogZeroAlloc(LogLevel.Error, message, fields, exception);
    }

    //
    // Inlining strategy: each public log method (Trace, Debug, etc.) is AggressiveInlining,
    // so the level check becomes a single comparison at the call site — the most common
    // outcome (filtered out) has zero call overhead. The Impl methods are NoInlining to
    // prevent the JIT from bloating call sites with the full field-merge/write logic.
    //

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void LogErgonomic(LogLevel level, string message, object? fields, Exception? exception)
    {
        if (MinLevel > level) return;
        if (LogSuppression.IsActive) return;
        LogErgonomicImpl(level, message, fields, exception);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LogErgonomicImpl(LogLevel level, string message, object? fields, Exception? exception)
    {
        if (_inLogCall) return;
        _inLogCall = true;
        try
        {
            if (fields == null && !LogScope.HasCurrent && _enrichers == null && _redactors == null
                && _filters == null)
            {
                WriteTo(level, message, ReadOnlySpan<Field>.Empty, exception);
                return;
            }

            var list = FieldListPool.Rent();
            try
            {
                ApplyEnrichers(list, level);
                LogScope.CopyCurrentTo(list);
                if (fields != null) FieldExtractor.ExtractInto(fields, list);
                var span = CollectionsMarshal.AsSpan(list);
                var count = ProcessFields(span);
                if (exception != null) exception = RedactException(exception);
                WriteTo(level, message, span[..count], exception);
            }
            finally
            {
                FieldListPool.Return(list);
            }
        }
        catch (Exception ex)
        {
            // A log call must never crash the application.
            HandleInternalError(ex);
        }
        finally
        {
            _inLogCall = false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void LogZeroAlloc(LogLevel level, string message, ReadOnlySpan<Field> fields, Exception? exception)
    {
        if (MinLevel > level) return;
        if (LogSuppression.IsActive) return;
        LogZeroAllocImpl(level, message, fields, exception);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LogZeroAllocImpl(LogLevel level, string message, ReadOnlySpan<Field> fields, Exception? exception)
    {
        if (_inLogCall) return;
        _inLogCall = true;
        try
        {
            if (!LogScope.HasCurrent && _enrichers == null && _redactors == null && _filters == null)
            {
                WriteTo(level, message, fields, exception);
                return;
            }

            var list = FieldListPool.Rent();
            try
            {
                ApplyEnrichers(list, level);
                LogScope.CopyCurrentTo(list);
                foreach (var f in fields) list.Add(f);
                var span = CollectionsMarshal.AsSpan(list);
                var count = ProcessFields(span);
                if (exception != null) exception = RedactException(exception);
                WriteTo(level, message, span[..count], exception);
            }
            finally
            {
                FieldListPool.Return(list);
            }
        }
        catch (Exception ex)
        {
            // A log call must never crash the application.
            HandleInternalError(ex);
        }
        finally
        {
            _inLogCall = false;
        }
    }

    private void ApplyEnrichers(List<Field> target, LogLevel level)
    {
        if (_enrichers == null) return;
        foreach (ref readonly var entry in _enrichers.AsSpan())
        {
            if (entry.MinLevel > level) continue;
            try
            {
                entry.Enricher.Enrich(target);
            }
            catch (Exception ex)
            {
                // Enricher failure must not crash the pipeline
                HandleInternalError(ex);
            }
        }
    }

    //
    // Single-pass field processing: filter, deduplicate, redact
    //

    private int ProcessFields(Span<Field> fields)
    {
        var write = 0;
        for (var i = 0; i < fields.Length; i++)
        {
            var key = fields[i].Key;
            if (IsFiltered(key)) continue;
            if (HasLaterDuplicate(fields, i)) continue;

            fields[write] = fields[i];
            ApplyRedactors(ref fields[write]);
            write++;
        }
        return write;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsFiltered(string key)
    {
        if (_filters == null) return false;
        foreach (var filter in _filters)
            try
            {
                if (filter.ShouldSkip(key)) return true;
            }
            catch (Exception ex)
            {
                // Filter failure must not crash the pipeline
                HandleInternalError(ex);
            }
        return false;
    }

    private static bool HasLaterDuplicate(Span<Field> fields, int index)
    {
        var key = fields[index].Key;
        for (var j = index + 1; j < fields.Length; j++)
            if (fields[j].Key == key) return true;
        return false;
    }

    private void ApplyRedactors(ref Field field)
    {
        if (_redactors == null) return;
        foreach (var redactor in _redactors)
            try
            {
                redactor.Redact(ref field);
            }
            catch (Exception ex)
            {
                // Redactor failure must not crash the pipeline
                HandleInternalError(ex);
            }
    }

    //
    // Exception redaction
    //

    // Inner exceptions deeper than this are dropped from the redacted copy rather than
    // passed through unredacted.
    private const int MaxRedactedExceptionDepth = 32;

    /// <summary>Message logged in place of an exception's text when redacting it failed.</summary>
    internal const string RedactionFailedMessage = "[exception redaction failed]";

    // Runs the redactors over the exception's message and Data values, and over those of
    // its inner exceptions. Returns the original instance when nothing changed, so sinks
    // see the exception exactly as thrown.
    private Exception RedactException(Exception exception)
    {
        if (_redactors == null) return exception;
        try
        {
            return RedactException(exception, 0);
        }
        catch (Exception ex)
        {
            // Reading the exception failed (a Data value's ToString or a Message getter
            // threw, or Data changed during enumeration). The original may hold text that
            // was about to be redacted, so log only its type and stack trace.
            HandleInternalError(ex);
            return new RedactedException(
                exception is RedactedException r ? r.OriginalType : exception.GetType(),
                RedactionFailedMessage, new ListDictionary(), exception.StackTrace, [], exception.HResult);
        }
    }

    private Exception RedactException(Exception exception, int depth)
    {
        var changed = false;

        // Redacted inner exceptions; allocated only once one of them changes.
        var innerCount = RedactedException.InnerCount(exception);
        Exception[]? inners = null;
        if (innerCount > 0 && depth + 1 >= MaxRedactedExceptionDepth)
        {
            inners = [];
            changed = true;
        }
        else
        {
            for (var i = 0; i < innerCount; i++)
            {
                var inner = RedactedException.InnerAt(exception, i);
                var redactedInner = RedactException(inner, depth + 1);
                if (ReferenceEquals(redactedInner, inner)) continue;
                inners ??= CopyInners(exception, innerCount);
                inners[i] = redactedInner;
                changed = true;
            }
        }

        var message = exception.Message;
        if (RedactText(ILogRedactor.ExceptionMessageKey, ref message)) changed = true;

        var data = exception.Data;
        ListDictionary? redactedData = null;
        if (data.Count > 0)
        {
            foreach (DictionaryEntry entry in data)
            {
                var text = entry.Value?.ToString();
                if (!RedactText(entry.Key.ToString() ?? "null", ref text)) continue;
                redactedData ??= CopyData(data);
                redactedData[entry.Key] = text;
            }
        }

        if (!changed && redactedData == null) return exception;

        var originalType = exception is RedactedException r ? r.OriginalType : exception.GetType();
        return new RedactedException(originalType, message ?? "", redactedData ?? CopyData(data),
            exception.StackTrace, inners ?? CopyInners(exception, innerCount), exception.HResult)
        {
            Source = exception.Source,
            HelpLink = exception.HelpLink,
        };

        static ListDictionary CopyData(IDictionary source)
        {
            var copy = new ListDictionary();
            foreach (DictionaryEntry e in source) copy[e.Key] = e.Value;
            return copy;
        }

        static Exception[] CopyInners(Exception source, int count)
        {
            var copy = new Exception[count];
            for (var i = 0; i < count; i++) copy[i] = RedactedException.InnerAt(source, i);
            return copy;
        }
    }

    // Passes the text to the redactors as a string field. Returns true if any of them
    // replaced it; the replacement is written back as text.
    private bool RedactText(string key, ref string? text)
    {
        var field = new Field(key, text!);
        ApplyRedactors(ref field);
        if (field.Type == FieldType.String && ReferenceEquals(field.RefValue, text)) return false;
        text = FieldText(in field);
        return true;
    }

    private static string? FieldText(in Field field)
    {
        var inv = CultureInfo.InvariantCulture;
        return field.Type switch
        {
            FieldType.String or FieldType.Object => field.RefValue?.ToString(),
            FieldType.Bool => field.BoolValue ? "true" : "false",
            FieldType.Int => field.IntValue.ToString(inv),
            FieldType.Long => field.LongValue.ToString(inv),
            FieldType.ULong => unchecked((ulong)field.LongValue).ToString(inv),
            FieldType.Float => field.FloatValue.ToString(inv),
            FieldType.Double => field.DoubleValue.ToString(inv),
            FieldType.Decimal => field.DecimalValue.ToString(inv),
            FieldType.Guid => field.GuidValue.ToString(),
            FieldType.DateTime => new DateTime(field.LongValue, DateTimeKind.Utc).ToString("O", inv),
            _ => null,
        };
    }

    private void WriteTo(LogLevel level, string message, ReadOnlySpan<Field> fields, Exception? exception)
    {
        var ts = DateTimeOffset.UtcNow;
        foreach (ref readonly var entry in _sinks.AsSpan())
        {
            if (entry.MinLevel > level) continue;
            try
            {
                if (entry.Enrichers == null)
                    entry.Sink.Write(ts, level, message, fields, exception);
                else
                    WriteWithEnrichers(ts, level, message, fields, exception, in entry);
            }
            catch (Exception ex)
            {
                // Sink failure must not affect other sinks
                HandleInternalError(ex);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteWithEnrichers(DateTimeOffset ts, LogLevel level, string message,
        ReadOnlySpan<Field> fields, Exception? exception, in SinkEntry entry)
    {
        var list = FieldListPool.Rent();
        try
        {
            foreach (var f in fields) list.Add(f);

            foreach (ref readonly var e in entry.Enrichers.AsSpan())
            {
                if (e.MinLevel > level) continue;
                try { e.Enricher.Enrich(list); }
                catch (Exception ex) { HandleInternalError(ex); }
            }

            var span = CollectionsMarshal.AsSpan(list);
            var count = ProcessFields(span);
            entry.Sink.Write(ts, level, message, span[..count], exception);
        }
        finally { FieldListPool.Return(list); }
    }

    public void Dispose()
    {
        foreach (ref readonly var entry in _sinks.AsSpan())
            try
            {
                entry.Sink.Dispose();
            }
            catch (Exception ex)
            {
                HandleInternalError(ex);
            }
    }
}
