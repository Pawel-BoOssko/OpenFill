// OpenFill - Metadata: wersja 0.5, data 2026-10-07 17:32
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OpenFill.Core.Logging;

/// <summary>One NDJSON log record. The same record goes to the file and to the panel.</summary>
public sealed record LogEvent(
    long Seq,
    DateTime TsUtc,
    string? RunId,
    string Source,
    string EventType,
    string Status,
    string Message,
    JsonNode? Data);

/// <summary>
/// Event log: NDJSON output (global and per run), secret redaction, broadcast to the panel.
/// The panel and the log file cannot drift apart, because both read the same stream.
/// With parallel tasks every task gets its own log from <see cref="Fork"/>: its own run id and run files, but the same app log,
/// usage file, sequence numbers and Published event.
/// </summary>
public sealed class EventLog : IDisposable
{
    public static readonly JsonSerializerOptions Ndjson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly EventLog _root;
    private readonly object _lock;          // one lock for the whole family (root and forks)
    private readonly string _logsDir;
    private StreamWriter? _commandWriter;
    private string? _taskKey;
    private readonly string _runsDir;
    private StreamWriter? _appWriter;       // root only
    private StreamWriter? _usageWriter;     // root only
    private StreamWriter? _runWriter;
    private StreamWriter? _networkWriter;
    private long _seq;                      // root only

    public string? CurrentRunId { get; private set; }
    public string? CurrentRunFile { get; private set; }
    public string? CurrentNetworkFile { get; private set; }

    public event Action<LogEvent>? Published;

    public EventLog(string logsDir, string runsDir)
    {
        _root = this;
        _lock = new object();
        _logsDir = logsDir;
        _runsDir = runsDir;
        Directory.CreateDirectory(_logsDir);
        Directory.CreateDirectory(_runsDir);
        var appFile = Path.Combine(_logsDir, $"app_{DateTime.UtcNow:yyyyMMdd}.ndjson");
        _appWriter = Open(appFile);
    }

    private EventLog(EventLog root)
    {
        _root = root;
        _lock = root._lock;
        _logsDir = root._logsDir;
        _runsDir = root._runsDir;
    }

    /// <summary>A log for one parallel task: own run id and files, shared app log, usage file, sequence and Published event.</summary>
    public EventLog Fork() => new(_root);

    private static StreamWriter Open(string path) =>
        new(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };

    public string BeginRun(string? runId = null, string? taskKey = null)
    {
        lock (_lock)
        {
            EndRunLocked();
            CurrentRunId = runId ?? $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
            CurrentRunFile = Path.Combine(_runsDir, $"run_{CurrentRunId}.ndjson");
            CurrentNetworkFile = Path.Combine(_runsDir, $"run_{CurrentRunId}_network.ndjson");
            _runWriter = Open(CurrentRunFile);
            _networkWriter = Open(CurrentNetworkFile);
            _taskKey = taskKey;
            var safeKey = string.IsNullOrWhiteSpace(taskKey) ? CurrentRunId : string.Concat(taskKey.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_'));
            _commandWriter = Open(Path.Combine(_runsDir, $"commands_{safeKey}.log"));
            _taskKey = null;
            return CurrentRunId;
        }
    }

    public void EndRun()
    {
        lock (_lock) EndRunLocked();
    }

    private void EndRunLocked()
    {
        _commandWriter?.Dispose();
        _commandWriter = null;
        _taskKey = null;
        _runWriter?.Dispose();
        _networkWriter?.Dispose();
        _runWriter = null;
        _networkWriter = null;
        CurrentRunId = null;
    }

    /// <summary>Writes an event. Data is redacted before being written and before being sent to the panel.</summary>
    public LogEvent Write(string source, string eventType, string message, object? data = null, string status = "ok")
    {
        JsonNode? node = data switch
        {
            null => null,
            JsonNode n => n,
            _ => JsonSerializer.SerializeToNode(data, Ndjson)
        };
        LogEvent ev;
        lock (_lock)
        {
            if (((source == "session" && eventType == "start") || (source == "app" && eventType == "tab")) && node is JsonObject start &&
                start["taskKey"] is JsonNode key)
                _taskKey = key.ToString();
            ev = new LogEvent(++_root._seq, DateTime.UtcNow, CurrentRunId, source, eventType, status,
                Redactor.Text(message), Redactor.Node(node));
            var line = JsonSerializer.Serialize(ev, Ndjson);
            try
            {
                _root._appWriter?.WriteLine(line);
                _runWriter?.WriteLine(line);
            }
            catch
            {
                // A log write failure must not stop the work.
            }
        }
        try { _root.Published?.Invoke(ev); } catch { /* a subscriber must not stop logging */ }
        return ev;
    }

    /// <summary>Append-only, human-readable full tool exchange. One file per run.</summary>
    public void WriteCommandCall(string call, string comment)
    {
        lock (_lock)
        {
            if (_commandWriter is null) return;
            try
            {
                _commandWriter.WriteLine($"// ZLECENIE: {_taskKey ?? CurrentRunId} | RUN: {CurrentRunId} | UTC: {DateTime.UtcNow:O}");
                _commandWriter.WriteLine(Redactor.Text(call) + " // " + Redactor.Text(comment).Replace("\r", " ").Replace("\n", " "));
            }
            catch { /* logging failure must not interrupt the task */ }
        }
    }
    public void WriteCommandResult(string result, bool ok, string? imageBase64 = null)
    {
        lock (_lock)
        {
            if (_commandWriter is null) return;
            try
            {
                _commandWriter.WriteLine("// WYNIK: " + (ok ? "OK" : "ERROR"));
                _commandWriter.WriteLine(Redactor.Text(result));
                if (imageBase64 is not null)
                    _commandWriter.WriteLine("// IMAGE_JPEG_BASE64:\n" + imageBase64);
                _commandWriter.WriteLine();
            }
            catch { /* logging failure must not interrupt the task */ }
        }
    }

    /// <summary>Raw network traffic (after redaction) to a separate file, without sending to the panel.</summary>
    public void WriteNetwork(object record)
    {
        lock (_lock)
        {
            if (_networkWriter is null) return;
            try
            {
                var node = Redactor.Node(JsonSerializer.SerializeToNode(record, Ndjson));
                _networkWriter.WriteLine(node?.ToJsonString(Ndjson));
            }
            catch
            {
                // same as above.
            }
        }
    }

    /// <summary>
    /// One line per model call (sizes, tokens, latency, model, task preview) in a monthly usage_YYYYMM.ndjson file.
    /// No prompts or page content are stored here - only numbers, so the file is safe to keep and share.
    /// </summary>
    public void WriteUsage(object record)
    {
        lock (_lock)
        {
            try
            {
                _root._usageWriter ??= Open(Path.Combine(_logsDir, $"usage_{DateTime.UtcNow:yyyyMM}.ndjson"));
                var node = Redactor.Node(JsonSerializer.SerializeToNode(record, Ndjson));
                _root._usageWriter.WriteLine(node?.ToJsonString(Ndjson));
            }
            catch
            {
                // Usage logging must never stop the work.
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            EndRunLocked();
            if (!ReferenceEquals(_root, this)) return; // a fork leaves the shared files to the root
            _usageWriter?.Dispose();
            _usageWriter = null;
            _appWriter?.Dispose();
            _appWriter = null;
        }
    }
}
