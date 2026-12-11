using System.IO.Ports;
using System.Text;

namespace LaserStudio.Core.Transport;

/// <summary>USB-serial transport (CH340 on the T1 Pro). Reads on a dedicated thread and splits lines.</summary>
public sealed class SerialTransport : ITransport
{
    private readonly string _portName;
    private readonly int _baud;
    private readonly bool _resetOnOpen;
    private SerialPort? _port;
    private Thread? _reader;
    private volatile bool _running;
    private readonly object _writeLock = new();
    private int _faulted;

    public SerialTransport(string portName, int baud = 115200, bool resetOnOpen = false)
    {
        _portName = portName;
        _baud = baud;
        _resetOnOpen = resetOnOpen;
    }

    public string Name => $"{_portName} @ {_baud}";
    public bool IsOpen => _port?.IsOpen == true && _running;

    public event Action<string>? LineReceived;
    public event Action<Exception>? Faulted;

    public void Open()
    {
        if (IsOpen) return;
        _faulted = 0;
        var p = new SerialPort(_portName, _baud, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            ReadTimeout = 200,
            WriteTimeout = 2000,
            Encoding = Encoding.ASCII,
            ReadBufferSize = 64 * 1024,
            WriteBufferSize = 16 * 1024,
            // ESP32 auto-reset circuits pull EN low on specific DTR/RTS combinations.
            // Keeping both de-asserted opens the port WITHOUT rebooting the controller.
            DtrEnable = false,
            RtsEnable = false,
        };
        p.Open();
        if (_resetOnOpen)
        {
            // Classic ESP32 auto-reset pulse: EN low via RTS, then release.
            p.RtsEnable = true;
            Thread.Sleep(120);
            p.RtsEnable = false;
        }
        p.DiscardInBuffer();
        _port = p;
        _running = true;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "GRBL serial reader" };
        _reader.Start();
    }

    private void ReadLoop()
    {
        var sb = new StringBuilder(256);
        var buf = new byte[4096];
        while (_running)
        {
            int n;
            try
            {
                var p = _port;
                if (p is null || !p.IsOpen) throw new IOException("Serial port closed.");
                n = p.Read(buf, 0, buf.Length);
            }
            catch (TimeoutException) { continue; }
            catch (Exception ex)
            {
                if (_running) RaiseFault(ex);
                return;
            }

            for (int i = 0; i < n; i++)
            {
                char c = (char)buf[i];
                if (c == '\n' || c == '\r')
                {
                    if (sb.Length > 0)
                    {
                        var line = sb.ToString();
                        sb.Clear();
                        try { LineReceived?.Invoke(line); } catch { /* listener bugs must not kill the reader */ }
                    }
                }
                else if (c >= 0x20 && c < 0x7F)
                {
                    if (sb.Length < 1024) sb.Append(c);
                }
            }
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        var p = _port;
        if (p is null || !p.IsOpen) throw new InvalidOperationException("Not connected.");
        var arr = data.ToArray();
        Exception? failure = null;
        lock (_writeLock)
        {
            try { p.BaseStream.Write(arr, 0, arr.Length); p.BaseStream.Flush(); }
            catch (Exception ex) { failure = ex; }
        }
        // Never raise Faulted while holding _writeLock: listeners take their own locks (lock-order inversion).
        if (failure is not null)
        {
            RaiseFault(failure);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }

    /// <summary>
    /// Raises <see cref="Faulted"/> once, asynchronously on the thread pool, so that no caller's locks
    /// (the write lock, a listener's lock held around Write) are held while listeners run.
    /// </summary>
    private void RaiseFault(Exception ex)
    {
        if (Interlocked.Exchange(ref _faulted, 1) == 1) return;
        _running = false;
        var handler = Faulted;
        if (handler is null) return;
        ThreadPool.QueueUserWorkItem(_ => { try { handler(ex); } catch { } });
    }

    public void Close()
    {
        _running = false;
        var p = _port;
        _port = null;
        try { p?.Close(); } catch { }
        try { p?.Dispose(); } catch { }
        if (_reader is { } t && t != Thread.CurrentThread) t.Join(500);
        _reader = null;
    }

    public void Dispose() => Close();
}
