using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Enabot.Tutk;

internal enum TutkTextEncodingMode
{
    NativeAnsi,
    Utf8
}

internal sealed record TutkConnectionOptions(
    int Channel,
    int TimeoutSeconds,
    int Resend,
    int SecurityMode,
    int AuthType,
    TutkTextEncodingMode TextEncoding)
{
    public static TutkConnectionOptions FromSettings(ITutkSettings settings)
    {
        var channel = settings.AvChannel;
        var timeout = settings.AvTimeoutSeconds;
        var resend = settings.AvResend;
        var securityMode = settings.AvSecurityMode;
        var authType = settings.AvAuthType;
        var encodingValue = settings.AvTextEncoding.Trim();
        var textEncoding = encodingValue?.ToLowerInvariant() switch
        {
            null or "" or "ansi" or "native-ansi" => TutkTextEncodingMode.NativeAnsi,
            "utf8" or "utf-8" => TutkTextEncodingMode.Utf8,
            _ => throw new InvalidOperationException(
                "Encoding must be ansi or utf8.")
        };

        return new TutkConnectionOptions(
            channel,
            timeout,
            resend,
            securityMode,
            authType,
            textEncoding);
    }

    public string TextEncodingName => TextEncoding == TutkTextEncodingMode.NativeAnsi
        ? "native-ANSI"
        : "UTF-8";

}

internal sealed class TutkDiagnosticLog
{
    private const int QueueCapacity = 512;
    private readonly string _path;
    private readonly BlockingCollection<string> _queue = new(
        new ConcurrentQueue<string>(), QueueCapacity);
    private readonly Task _writerTask;
    private bool _disposed;

    public TutkDiagnosticLog(string? configuredPath = null)
    {
        var effectivePath = configuredPath?.Trim();
        if (string.IsNullOrWhiteSpace(effectivePath))
            effectivePath = Environment.GetEnvironmentVariable("FAKEROLA_TUTK_DIAGNOSTIC_LOG")?.Trim();
        _path = string.IsNullOrWhiteSpace(effectivePath)
            ? string.Empty
            : System.IO.Path.Combine(AppContext.BaseDirectory, "Logs", System.IO.Path.GetFileName(effectivePath));
        _writerTask = _path.Length == 0 ? Task.CompletedTask : Task.Run(WriterLoop);
    }

    public string Path => _path;

    public void Write(string eventName, IReadOnlyDictionary<string, object?> fields)
    {
        if (_path.Length == 0) return;
        try
        {
            var record = new Dictionary<string, object?>(fields.Count + 2)
            {
                ["utc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["stopwatchTimestamp"] = Stopwatch.GetTimestamp(),
                ["event"] = eventName
            };
            foreach (var pair in fields)
                record[pair.Key] = SensitiveDataMasker.SanitizeDiagnosticField(pair.Key, pair.Value);

            var line = JsonSerializer.Serialize(record);
            if (!_disposed)
                _queue.TryAdd(line);
        }
        catch
        {
            // Diagnostics must never change the connection behavior.
        }
    }

    private void WriterLoop()
    {
        StreamWriter? writer = null;
        try
        {
            var directory = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
            writer = new StreamWriter(
                new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                new UTF8Encoding(false))
            {
                AutoFlush = true
            };
        }
        catch
        {
            // Continue draining the bounded queue even when the log path is unavailable.
        }

        try
        {
            foreach (var line in _queue.GetConsumingEnumerable())
            {
                try { writer?.WriteLine(line); } catch { }
            }
        }
        finally
        {
            writer?.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.CompleteAdding();
        try { _writerTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _queue.Dispose();
    }
}

internal sealed class TutkNativeCString : IDisposable
{
    private readonly bool _coTaskMem;
    private bool _disposed;

    private TutkNativeCString(
        nint pointer,
        bool coTaskMem,
        int byteLength,
        string encodingName,
        bool allAscii)
    {
        Pointer = pointer;
        _coTaskMem = coTaskMem;
        ByteLength = byteLength;
        EncodingName = encodingName;
        AllAscii = allAscii;
    }

    public nint Pointer { get; }
    public int ByteLength { get; }
    public string EncodingName { get; }
    public bool AllAscii { get; }

    public static TutkNativeCString Create(string value, TutkTextEncodingMode mode)
    {
        value ??= string.Empty;
        if (value.Contains('\0'))
            throw new ArgumentException("Native C must not contain NUL characters. ", nameof(value));
        if (mode == TutkTextEncodingMode.NativeAnsi)
        {
            var pointer = Marshal.StringToCoTaskMemAnsi(value);
            try
            {
                var bytes = ReadNullTerminated(pointer, Math.Max(1024, value.Length * 4 + 16));
                return new TutkNativeCString(
                    pointer,
                    coTaskMem: true,
                    bytes.Length,
                    "native-ANSI/CoTaskMem",
                    bytes.All(static b => b < 0x80));
            }
            catch
            {
                Marshal.FreeCoTaskMem(pointer);
                throw;
            }
        }

        var utf8 = Encoding.UTF8.GetBytes(value);
        var utf8Pointer = Marshal.AllocHGlobal(utf8.Length + 1);
        Marshal.Copy(utf8, 0, utf8Pointer, utf8.Length);
        Marshal.WriteByte(utf8Pointer, utf8.Length, 0);
        return new TutkNativeCString(
            utf8Pointer,
            coTaskMem: false,
            utf8.Length,
            "UTF-8/AllocHGlobal",
            utf8.All(static b => b < 0x80));
    }

    public Dictionary<string, object?> ToMetadata()
    {
        return new Dictionary<string, object?>
        {
            ["byteLength"] = ByteLength,
            ["encoding"] = EncodingName,
            ["nulTerminated"] = true,
            ["allAscii"] = AllAscii,
            ["redacted"] = true
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_coTaskMem)
            Marshal.FreeCoTaskMem(Pointer);
        else
            Marshal.FreeHGlobal(Pointer);
    }

    private static byte[] ReadNullTerminated(nint pointer, int maximumBytes)
    {
        var bytes = new byte[maximumBytes];
        for (var index = 0; index < maximumBytes; index++)
        {
            var value = Marshal.ReadByte(pointer, index);
            if (value == 0)
                return bytes[..index];
            bytes[index] = value;
        }

        throw new InvalidOperationException("Native C Missing NUL terminator. ");
    }

}

