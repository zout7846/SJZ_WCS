using System.Net.Sockets;
using System.Text;

namespace Service.RGV;

/// <summary>每台 RGV 单独触发自己的相机。每次扫码使用新的 TCP 连接。</summary>
internal sealed class RgvScannerConnection
{
    // 相机接收 ASCII 原始字节 42 52 43 5F 3F。问号后面不附加换行。
    private static readonly byte[] TriggerCommand = "BRC_?"u8.ToArray();
    private const int PalletCodeLength = 10; // 与 PLC/RGV 的托盘号 String[10] 一致。

    public SemaphoreSlim Gate { get; } = new(1, 1);
    public bool IsScanning => Gate.CurrentCount == 0;

    public async Task<string> ScanAsync(string address, int port, int timeoutMs, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(timeoutMs);
        using TcpClient client = new();
        await client.ConnectAsync(address, port, timeout.Token);
        using NetworkStream stream = client.GetStream();
        await stream.WriteAsync(TriggerCommand, timeout.Token);
        return await ReadPalletCodeAsync(stream, timeout.Token);
    }

    private static async Task<string> ReadPalletCodeAsync(NetworkStream stream, CancellationToken token)
    {
        // TCP 可以拆包。收到 CR/LF 或对端结束发送后，才将完整条码按 ASCII 解码。
        byte[] buffer = new byte[128];
        byte[] code = new byte[PalletCodeLength];
        int length = 0;
        while (true)
        {
            int count;
            if (length == 0)
            {
                count = await stream.ReadAsync(buffer, token);
            }
            else
            {
                // 现场相机发完条码后既不关连接也不发 CR/LF。首包之后短等一小段，
                // 没有后续字节就视为本条码已完整，避免一直等到整体超时。
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(200);
                try { count = await stream.ReadAsync(buffer, idle.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return DecodePalletCode(code, length);
                }
            }
            if (count == 0) return DecodePalletCode(code, length);

            for (int i = 0; i < count; i++)
            {
                byte value = buffer[i];
                if (value is 13 or 10) return DecodePalletCode(code, length);
                if (value is < 33 or > 126 || length == code.Length)
                    throw new IOException("TCP 相机返回的托盘号不是 1～10 位可打印 ASCII 字符");
                code[length++] = value;
            }
        }
    }

    private static string DecodePalletCode(byte[] code, int length)
    {
        if (length == 0) throw new IOException("TCP 相机返回空托盘号");
        return Encoding.ASCII.GetString(code, 0, length);
    }
}
