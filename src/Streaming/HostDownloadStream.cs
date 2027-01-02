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
    private bool _terminated;
    private bool _disposed;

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
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(HostDownloadStream));
        }

        if (count <= 0)
        {
            return 0;
        }

        if (_terminated)
        {
            return 0;
        }

        if (_position >= _size)
        {
            // 零字节或已读满声明长度：只做一次终止/额外数据校验，不消费正文
            VerifyEnd();
            return 0;
        }

        EnsureOpened();

        // 对照声明的文件长度，绝不向主机请求超过 _size 的正文
        var want = (int)Math.Min(count, _size - _position);
        var temp = new byte[want];
        var total = 0;
        while (total < want)
        {
            var n = NativeTls.DownloadRead(_handle, temp, want - total);
            if (n < 0)
            {
                CloseHandle();
                throw new IOException("下载中断");
            }

            if (n == 0)
            {
                break;
            }

            Buffer.BlockCopy(temp, 0, buffer, offset + total, n);
            total += n;
        }

        if (total < want)
        {
            CloseHandle();
            throw new IOException("下载内容短于声明长度");
        }

        _position += total;

        if (_position >= _size)
        {
            // 读到最后一个字节后额外探测 1 字节：正常结束返回 0，负为截断，正为额外数据
            VerifyEnd();
        }

        return total;
    }

    private void EnsureOpened()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(HostDownloadStream));
        }

        if (_handle != IntPtr.Zero)
        {
            return;
        }

        var cert = CredStore.CrtPath;
        var key = CredStore.KeyPath;
        _handle = NativeTls.DownloadOpen(_host, _port, _target, cert, key, out var error);
        if (_handle == IntPtr.Zero)
        {
            throw new IOException($"打开下载失败：{error}");
        }
    }

    private void VerifyEnd()
    {
        EnsureOpened();
        var extra = new byte[1];
        var n = NativeTls.DownloadRead(_handle, extra, 1);
        if (n < 0)
        {
            CloseHandle();
            throw new IOException("下载结束校验失败");
        }

        if (n != 0)
        {
            CloseHandle();
            throw new IOException("下载内容超过声明长度");
        }

        _terminated = true;
        CloseHandle();
    }

    private void CloseHandle()
    {
        if (_handle != IntPtr.Zero)
        {
            NativeTls.DownloadClose(_handle);
            _handle = IntPtr.Zero;
        }
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        CloseHandle();
        base.Dispose(disposing);
    }
}
