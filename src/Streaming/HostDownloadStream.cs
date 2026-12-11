using System;
using System.IO;

namespace MoonlightWinUI;

/// <summary>
/// 主机文件传输的只读流：Shell 复制虚拟文件时按它的读取节奏从主机拉数据，
/// 于是**系统自带的复制进度窗口**就是按这个流推进的（我们不需要画任何进度条）。
/// 协议：<c>GET /api/v1/file-transfer/&lt;id&gt;/&lt;index&gt;</c>（配对客户端证书，顺序流式）。
/// </summary>
internal sealed class HostDownloadStream : Stream
{
    private readonly string _host;
    private readonly int _port;
    private readonly string _target;
    private readonly long _size;

    private IntPtr _handle;
    private long _position;

    public HostDownloadStream(string host, int port, string target, long size)
    {
        _host = host;
        _port = port;
        _target = target;
        _size = size;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _size;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        if (_handle == IntPtr.Zero)
        {
            var cert = CredStore.CrtPath;
            var key = CredStore.KeyPath;
            _handle = NativeTls.DownloadOpen(_host, _port, _target, cert, key, out var error);
            if (_handle == IntPtr.Zero)
            {
                throw new IOException($"打开下载失败：{error}");
            }
        }

        // 网络读可能一次给不满，循环到满足 count 或读到结尾
        var temp = new byte[count];
        var total = 0;
        while (total < count)
        {
            var n = NativeTls.DownloadRead(_handle, temp, count - total);
            if (n < 0)
            {
                throw new IOException("下载中断");
            }

            if (n == 0)
            {
                break;
            }

            Buffer.BlockCopy(temp, 0, buffer, offset + total, n);
            total += n;
        }

        _position += total;
        return total;
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (_handle != IntPtr.Zero)
        {
            NativeTls.DownloadClose(_handle);
            _handle = IntPtr.Zero;
        }

        base.Dispose(disposing);
    }
}
