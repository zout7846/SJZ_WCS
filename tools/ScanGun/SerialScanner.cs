using System.IO.Ports;
using System.Text;

namespace ScanGun;

/// <summary>
/// 单台串口扫码枪：负责打开/关闭串口、按回车或空闲超时拆包，并把完整条码抛给界面。
/// </summary>
internal sealed class SerialScanner : IDisposable
{
    private readonly ScannerConfig _config;
    private readonly SerialPort _port;
    private readonly StringBuilder _buffer = new();
    private readonly System.Threading.Timer _idleTimer;
    private readonly object _gate = new();
    private bool _disposed;

    public event Action<ScannerConfig, string>? BarcodeRead;

    public event Action<ScannerConfig, string>? Error;

    public SerialScanner(ScannerConfig config)
    {
        _config = config;
        _port = new SerialPort(config.PortName, config.BaudRate, ParseParity(config.Parity),
            config.DataBits, ParseStopBits(config.StopBits))
        {
            Handshake = Handshake.None,
            ReceivedBytesThreshold = 1,
            ReadTimeout = 500,
            WriteTimeout = 500,
            Encoding = Encoding.UTF8
        };
        _port.DataReceived += Port_DataReceived;
        _port.ErrorReceived += (_, e) => ReportError("串口错误：" + e.EventType);
        _idleTimer = new System.Threading.Timer(OnIdle, null, Timeout.Infinite, Timeout.Infinite);
    }

    public bool IsOpen
    {
        get
        {
            try
            {
                return _port.IsOpen;
            }
            catch
            {
                return false;
            }
        }
    }

    public void Open()
    {
        if (_disposed || _port.IsOpen)
        {
            return;
        }

        _port.Open();
    }

    public void Close()
    {
        try
        {
            if (_port.IsOpen)
            {
                _port.Close();
            }
        }
        catch
        {
            // 关闭失败不阻塞界面，下一次启停会重新创建实例。
        }
    }

    private void Port_DataReceived(object sender, SerialDataReceivedEventArgs e)
    {
        try
        {
            string text = _port.ReadExisting();
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            lock (_gate)
            {
                _buffer.Append(text);
                if (_config.Suffix == "Enter")
                {
                    if (text.Contains('\r') || text.Contains('\n'))
                    {
                        FlushBuffer();
                    }
                }
                else
                {
                    // 无结束符：每次收到数据后重新计时，80ms 内无新数据视为一次完整扫码。
                    _idleTimer.Change(80, Timeout.Infinite);
                }
            }
        }
        catch (Exception ex)
        {
            ReportError("读取串口失败：" + ex.Message);
        }
    }

    private void OnIdle(object? state)
    {
        lock (_gate)
        {
            FlushBuffer();
        }
    }

    private void FlushBuffer()
    {
        if (_disposed || _buffer.Length == 0)
        {
            return;
        }

        string raw = _buffer.ToString();
        _buffer.Clear();
        foreach (string part in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string code = part.Trim().Trim('\0');
            if (code.Length == 0)
            {
                continue;
            }

            BarcodeRead?.Invoke(_config, code);
        }
    }

    private void ReportError(string message)
    {
        Error?.Invoke(_config, message);
    }

    private static Parity ParseParity(string value)
    {
        return value switch
        {
            "Even" => Parity.Even,
            "Odd" => Parity.Odd,
            "Mark" => Parity.Mark,
            "Space" => Parity.Space,
            _ => Parity.None
        };
    }

    private static StopBits ParseStopBits(string value)
    {
        return value switch
        {
            "Two" => StopBits.Two,
            "OnePointFive" => StopBits.OnePointFive,
            _ => StopBits.One
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch
        {
            // 已释放时忽略。
        }

        _idleTimer.Dispose();
        _port.DataReceived -= Port_DataReceived;
        Close();
        _port.Dispose();
    }
}
