using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace CcbScanResend;

/// <summary>
/// 全局低级键盘钩子：CCB 扫码器作为键盘设备输入，不依赖工具窗口焦点。
/// 连续输入间隔不超过 150ms 视为同一条码，停顿后由 <see cref="TakeIdle"/> 取走。
/// </summary>
internal sealed class BarcodeKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int VK_RETURN = 0x0D;
    // 连续输入允许的最大间隔：放宽到 150ms，避免长监管码中间轻微停顿被截断。
    private const int MaxGapMs = 150;
    private const int MinLength = 6;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    private readonly LowLevelKeyboardProc _proc;
    private readonly StringBuilder _buffer = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private IntPtr _hookId;
    private long _firstTick;
    private long _lastTick;

    public event Action<string>? Barcode;

    public bool IsInstalled => _hookId != IntPtr.Zero;

    public BarcodeKeyboardHook()
    {
        _proc = HookCallback;
        using Process process = Process.GetCurrentProcess();
        using ProcessModule module = process.MainModule!;
        _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(module.ModuleName), 0);
    }

    public void Dispose()
    {
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }

    /// <summary>
    /// 扫码结束判定：输入停顿超过 idleMs 毫秒且长度足够时，取走整串条码（无需回车）。
    /// </summary>
    public string? TakeIdle(int idleMs)
    {
        if (_firstTick == 0 || _buffer.Length < MinLength) return null;
        if (_clock.ElapsedMilliseconds - _lastTick < idleMs) return null;
        string code = _buffer.ToString();
        _buffer.Clear();
        _firstTick = 0;
        _lastTick = 0;
        return code;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
        {
            KbdLlHookStruct info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            long now = _clock.ElapsedMilliseconds;
            char c = MapChar(info.VkCode);
            if (info.VkCode == VK_RETURN)
            {
                // 回车结束：只有快速连续输入且长度足够才当作一次扫码。
                if (_buffer.Length >= MinLength)
                {
                    string code = _buffer.ToString();
                    _buffer.Clear();
                    _firstTick = 0;
                    Barcode?.Invoke(code);
                }
                else
                {
                    _buffer.Clear();
                    _firstTick = 0;
                }
            }
            else if (c != '\0')
            {
                if (_firstTick == 0)
                {
                    _firstTick = now;
                    _lastTick = now;
                    _buffer.Clear();
                    _buffer.Append(c);
                }
                else if (now - _lastTick <= MaxGapMs)
                {
                    _lastTick = now;
                    if (_buffer.Length < 128) _buffer.Append(c);
                }
                else
                {
                    // 间隔过长说明不是扫码枪连续输入，重新开始累积。
                    _firstTick = now;
                    _lastTick = now;
                    _buffer.Clear();
                    _buffer.Append(c);
                }
            }
            else if (info.VkCode != 0x10 && info.VkCode != 0x11 && info.VkCode != 0x12
                && info.VkCode != 0xA0 && info.VkCode != 0xA1 && info.VkCode != 0xA2)
            {
                // 其它按键（空格、符号等）打断当前累积。
                _buffer.Clear();
                _firstTick = 0;
                _lastTick = 0;
            }
        }

        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private static char MapChar(uint vk)
    {
        if (vk >= 0x30 && vk <= 0x39) return (char)vk;
        if (vk >= 0x41 && vk <= 0x5A) return (char)vk;
        if (vk >= 0x60 && vk <= 0x69) return (char)('0' + (vk - 0x60));
        return '\0';
    }
}
