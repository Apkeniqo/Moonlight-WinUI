using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace MoonlightWinUI;

/// <summary>
/// 虚拟文件剪贴板（移植自 Osmium 的 <c>WindowsVirtualClipboard</c>，MIT）：
/// 描述符只描述文件，内容在 Explorer 复制时通过自实现的 <see cref="RemoteFileStream"/> 按需读取。
/// 这样 Shell 弹出的是它自己的「正在复制…」窗口（简化样式，带进度），
/// 而且读取源是本地 staging 文件，不会像网络流那样卡住资源管理器。
///
/// 关键细节（都是踩过的坑）：
///   - <c>FILEDESCRIPTORW</c> 必须包含 POINTL；<c>FD_UNICODE = 0x80000000</c>
///   - <c>EnumFormatEtc</c> 用系统的 <c>SHCreateStdEnumFmtEtc</c>，并且每个文件一条 FileContents
///   - <c>Stat</c> 返回真实 <c>cbSize</c>，否则 Shell 报“磁盘空间不足”
///   - 放完后用 <c>OleIsCurrentClipboard</c> 校验，Shell 会缓存旧对象
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
internal sealed class WindowsVirtualClipboard : IDataObject, IDataObjectAsyncCapability
{
    private const int SOk = 0;
    private const int DataSSameFormatEtc = 0x00040130;
    private const int Unsupported = unchecked((int)0x80004001);
    private const int InvalidFormat = unchecked((int)0x80040064);
    private const int ReadFailed = unchecked((int)0x8003001E);
    private const int OutOfMemory = unchecked((int)0x8007000E);
    private const int DvEDvAspect = unchecked((int)0x8004006B);
    private const int DvETymed = unchecked((int)0x80040069);
    private const int OleEAdviseNotSupported = unchecked((int)0x80040003);

    private static readonly short Descriptors = unchecked((short)RegisterClipboardFormatW("FileGroupDescriptorW"));
    private static readonly short Contents = unchecked((short)RegisterClipboardFormatW("FileContents"));
    private static readonly short DropEffect = unchecked((short)RegisterClipboardFormatW("Preferred DropEffect"));

    private sealed class Entry
    {
        public string RelPath = string.Empty;   // 反斜杠相对路径（Shell 据此建目录）
        public long Size;
        public bool IsDir;
        public string? LocalPath;               // 缓存文件（目录为 null）
        public Func<Stream?>? OpenStream;       // 粘贴时才调用：按需从主机拉数据
    }

    private readonly List<Entry> _entries = new();
    private bool _asyncMode = true;

    public static Action<string>? Logger;

    public int FileCount
    {
        get
        {
            var n = 0;
            foreach (var e in _entries)
            {
                if (!e.IsDir)
                {
                    n++;
                }
            }

            return n;
        }
    }

    public void Add(string relPath, long size, bool isDir, string? localPath = null, Func<Stream?>? openStream = null)
        => _entries.Add(new Entry
        {
            RelPath = relPath.Replace('/', '\\'),
            Size = size,
            IsDir = isDir,
            LocalPath = localPath,
            OpenStream = openStream,
        });

    /// <summary>放进剪贴板；返回 HRESULT（0 成功）。</summary>
    public int Publish()
    {
        if (_entries.Count == 0)
        {
            return InvalidFormat;
        }

        try
        {
            OleInitialize(IntPtr.Zero);
            ((IDataObjectAsyncCapability)this).SetAsyncMode(true);

            var hr = OleSetClipboard(this);
            var current = OleIsCurrentClipboard(this) == 0;
            Logger?.Invoke($"clipboard(virtual)：OleSetClipboard hr=0x{hr:X8} entries={_entries.Count} " +
                           $"files={FileCount} current={current}");
            return hr;
        }
        catch (Exception ex)
        {
            Logger?.Invoke($"clipboard(virtual)：异常 {ex.GetType().Name} hresult=0x{ex.HResult:X8}");
            return unchecked((int)0x80004005);
        }
    }

    // ---------------- IDataObject ----------------

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;

        if (QueryGetData(ref format) != SOk)
        {
            throw new COMException("Invalid clipboard format.", InvalidFormat);
        }

        if (format.cfFormat == Contents)
        {
            if (!TryGetFileIndex(format.lindex, out var index))
            {
                throw new COMException("Bad file index.", InvalidFormat);
            }

            var stream = new RemoteFileStream(_entries[index]);
            medium.tymed = TYMED.TYMED_ISTREAM;
            medium.unionmember = Marshal.GetComInterfaceForObject(stream, typeof(IStream));
            medium.pUnkForRelease = null;
            Logger?.Invoke($"clipboard(virtual)：交出文件流 index={index} size={_entries[index].Size} " +
                           $"pathLen={_entries[index].RelPath.Length}");
            return;
        }

        if (format.cfFormat == DropEffect)
        {
            var effect = GlobalAlloc(GmemMoveable, (UIntPtr)4);
            if (effect == IntPtr.Zero)
            {
                throw new COMException(null, OutOfMemory);
            }

            var p = GlobalLock(effect);
            if (p != IntPtr.Zero)
            {
                Marshal.WriteInt32(p, 1);   // DROPEFFECT_COPY
                GlobalUnlock(effect);
            }

            medium.tymed = TYMED.TYMED_HGLOBAL;
            medium.unionmember = effect;
            medium.pUnkForRelease = null;
            return;
        }

        var handle = AllocateDescriptors();
        if (handle == IntPtr.Zero)
        {
            throw new COMException(null, OutOfMemory);
        }

        medium.tymed = TYMED.TYMED_HGLOBAL;
        medium.unionmember = handle;
        medium.pUnkForRelease = null;
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium)
        => throw new COMException(null, Unsupported);

    public int QueryGetData(ref FORMATETC format)
    {
        if (format.dwAspect != DVASPECT.DVASPECT_CONTENT)
        {
            return DvEDvAspect;
        }

        if (format.cfFormat == Descriptors || format.cfFormat == DropEffect)
        {
            return (format.tymed & TYMED.TYMED_HGLOBAL) != 0 ? SOk : DvETymed;
        }

        if (format.cfFormat == Contents && (format.tymed & TYMED.TYMED_ISTREAM) != 0 &&
            TryGetFileIndex(format.lindex, out _))
        {
            return SOk;
        }

        return InvalidFormat;
    }

    private bool TryGetFileIndex(int requested, out int index)
    {
        index = requested == -1 && FileCount == 1 ? FirstFileIndex() : requested;
        return index >= 0 && index < _entries.Count && !_entries[index].IsDir;
    }

    private int FirstFileIndex()
    {
        for (var i = 0; i < _entries.Count; i++)
        {
            if (!_entries[i].IsDir)
            {
                return i;
            }
        }

        return -1;
    }

    public int GetCanonicalFormatEtc(ref FORMATETC input, out FORMATETC output)
    {
        output = input;
        output.ptd = IntPtr.Zero;
        return DataSSameFormatEtc;
    }

    public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release)
    {
        if (release)
        {
            ReleaseStgMedium(ref medium);
        }
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET)
        {
            throw new COMException("Unsupported clipboard direction.", Unsupported);
        }

        var formats = new List<FORMATETC>(_entries.Count + 2)
        {
            new()
            {
                cfFormat = Descriptors,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = TYMED.TYMED_HGLOBAL,
            },
        };

        // 每个**文件**一条 FileContents（目录没有内容）；只列一条时 Shell 只会复制第一个文件
        for (var i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].IsDir)
            {
                continue;
            }

            formats.Add(new FORMATETC
            {
                cfFormat = Contents,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = i,
                tymed = TYMED.TYMED_ISTREAM,
            });
        }

        formats.Add(new FORMATETC
        {
            cfFormat = DropEffect,
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            tymed = TYMED.TYMED_HGLOBAL,
        });

        Logger?.Invoke($"clipboard(virtual)：EnumFormatEtc 提供 {formats.Count} 项（files={FileCount}）");
        if (SHCreateStdEnumFmtEtc((uint)formats.Count, formats.ToArray(), out var enumerator) != 0 ||
            enumerator is null)
        {
            throw new COMException("SHCreateStdEnumFmtEtc failed", Unsupported);
        }

        return enumerator;
    }

    public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection)
    {
        connection = 0;
        return OleEAdviseNotSupported;
    }

    public void DUnadvise(int connection) { }

    public int EnumDAdvise(out IEnumSTATDATA? enumerator)
    {
        enumerator = null;
        return Unsupported;
    }

    // ---------------- IDataObjectAsyncCapability ----------------

    public void SetAsyncMode(bool enabled) => _asyncMode = enabled;
    public void GetAsyncMode(out bool enabled) => enabled = _asyncMode;
    public void StartOperation(IntPtr context) { }
    public void InOperation(out bool pending) => pending = false;
    public void EndOperation(IntPtr result, IntPtr context, uint effects) { }

    // ---------------- 描述符 ----------------

    private IntPtr AllocateDescriptors()
    {
        var stride = Marshal.SizeOf<FileDescriptor>();
        var header = 4;   // UINT cItems 后紧跟 FILEDESCRIPTORW（Pack=4，无额外 padding）
        var total = header + stride * _entries.Count;

        var handle = GlobalAlloc(GmemMoveable, (UIntPtr)(uint)total);
        if (handle == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(handle);
            return IntPtr.Zero;
        }

        try
        {
            Marshal.WriteInt32(ptr, _entries.Count);

            for (var i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                var flags = entry.IsDir
                    ? 0x80000004u    // FD_UNICODE | FD_ATTRIBUTES
                    : 0x80004044u;   // FD_UNICODE | FD_PROGRESSUI | FD_FILESIZE | FD_ATTRIBUTES

                Marshal.StructureToPtr(new FileDescriptor
                {
                    Flags = flags,
                    Attributes = entry.IsDir ? 0x10u : 0x80u,   // DIRECTORY / NORMAL
                    HighSize = (uint)(entry.Size >> 32),
                    LowSize = unchecked((uint)entry.Size),
                    Name = entry.RelPath,
                }, ptr + header + stride * i, false);

                if (i < 12)
                {
                    Logger?.Invoke($"clipboard(virtual)：条目#{i} pathLen={entry.RelPath.Length} size={entry.Size} " +
                                   $"dir={entry.IsDir} off={header + stride * i} flags=0x{flags:X8}");
                }
            }

            Logger?.Invoke($"clipboard(virtual)：描述符 header={header} stride={stride} " +
                           $"count={_entries.Count} total={total}");
        }
        finally
        {
            GlobalUnlock(handle);
        }

        return handle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    private struct FileDescriptor
    {
        public uint Flags;
        public Guid Class;
        public int Width;
        public int Height;
        public int X;
        public int Y;
        public uint Attributes;
        public long Created;
        public long Accessed;
        public long Modified;
        public uint HighSize;
        public uint LowSize;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Name;
    }

    // ---------------- IStream（从本地缓存文件读，不碰网络） ----------------

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class RemoteFileStream : IStream, IDisposable
    {
        private const int JumpBufferSize = 64 * 1024;

        private readonly Entry _entry;
        private long _position;
        private long _streamPos;
        private Stream? _stream;
        private bool _disposed;

        public RemoteFileStream(Entry entry)
        {
            _entry = entry;
        }

        public void Read(byte[] buffer, int count, IntPtr read)
        {
            if (count < 0 || count > buffer.Length)
            {
                throw new COMException(null, InvalidFormat);
            }

            if (_disposed)
            {
                throw new COMException(null, ReadFailed);
            }

            var want = (int)Math.Min(count, Math.Max(0, _entry.Size - _position));
            var total = 0;
            try
            {
                if (want > 0)
                {
                    var stream = EnsurePosition(_position);
                    while (total < want)
                    {
                        var n = stream.Read(buffer, total, want - total);
                        if (n <= 0)
                        {
                            throw new IOException("传输流提前结束");
                        }

                        total += n;
                        _streamPos += n;
                    }

                    _position += total;

                    // 读满声明长度后立即释放底层流；后续 Seek 回绕时按需重新打开
                    if (_position >= _entry.Size)
                    {
                        ReleaseStream();
                    }
                }

                if (read != IntPtr.Zero)
                {
                    Marshal.WriteInt32(read, total);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReleaseStream();
                throw new COMException(ex.Message, ReadFailed);
            }
        }

        private Stream EnsurePosition(long target)
        {
            if (_stream is not null && _streamPos == target)
            {
                return _stream;
            }

            if (_stream is not null && _stream.CanSeek)
            {
                if (target > _stream.Length)
                {
                    throw new IOException("传输流提前结束");
                }

                _stream.Position = target;
                _streamPos = target;
                return _stream;
            }

            // 不可定位（或位置不连续）：释放旧流，重新打开并从开头跳读，避免从错误位置继续
            ReleaseStream();
            var stream = OpenStream();
            _stream = stream;

            if (target == 0)
            {
                return stream;
            }

            if (stream.CanSeek)
            {
                if (target > stream.Length)
                {
                    throw new IOException("传输流提前结束");
                }

                stream.Position = target;
                _streamPos = target;
                return stream;
            }

            // 有界缓冲跳读：只保留固定大小的跳读缓冲，不缓存整个文件
            var buffer = new byte[JumpBufferSize];
            var remaining = target;
            while (remaining > 0)
            {
                var n = stream.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                if (n <= 0)
                {
                    throw new IOException("传输流提前结束");
                }

                remaining -= n;
                _streamPos += n;
            }

            return stream;
        }

        private Stream OpenStream()
        {
            // 优先按需打开（从主机流式下载）；没有工厂才退回本地缓存文件
            if (_entry.OpenStream is not null)
            {
                var opened = _entry.OpenStream();
                if (opened is null)
                {
                    throw new IOException("打开传输流失败");
                }

                Logger?.Invoke($"clipboard(virtual)：开始传输 pathLen={_entry.RelPath.Length}（{_entry.Size} 字节）");
                return opened;
            }

            var path = _entry.LocalPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                throw new IOException("缓存文件不存在");
            }

            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }

        private void ReleaseStream()
        {
            var stream = _stream;
            _stream = null;
            _streamPos = 0;
            try
            {
                stream?.Dispose();
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ReleaseStream();
            GC.SuppressFinalize(this);
        }

        ~RemoteFileStream()
        {
            ReleaseStream();
        }

        public void Seek(long move, int origin, IntPtr position)
        {
            if (_disposed)
            {
                throw new COMException(null, ReadFailed);
            }

            var start = origin switch
            {
                0 => 0L,
                1 => _position,
                2 => _entry.Size,
                _ => -1L,
            };

            if (start < 0 || move < -start || move > long.MaxValue - start)
            {
                throw new COMException(null, InvalidFormat);
            }

            _position = start + move;
            if (position != IntPtr.Zero)
            {
                Marshal.WriteInt64(position, _position);
            }
        }

        public void CopyTo(IStream target, long count, IntPtr read, IntPtr written)
        {
            var buffer = new byte[64 * 1024];
            long done = 0;
            while (done < count)
            {
                var ask = (int)Math.Min(count - done, buffer.Length);
                var got = Marshal.AllocHGlobal(4);
                try
                {
                    Read(buffer, ask, got);
                    ask = Marshal.ReadInt32(got);
                }
                finally
                {
                    Marshal.FreeHGlobal(got);
                }

                if (ask == 0)
                {
                    break;
                }

                var wrote = Marshal.AllocHGlobal(4);
                try
                {
                    target.Write(buffer, ask, wrote);
                    if (Marshal.ReadInt32(wrote) != ask)
                    {
                        throw new COMException("Incomplete clipboard file write.", ReadFailed);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(wrote);
                }

                done += ask;
            }

            if (read != IntPtr.Zero)
            {
                Marshal.WriteInt64(read, done);
            }

            if (written != IntPtr.Zero)
            {
                Marshal.WriteInt64(written, done);
            }
        }

        public void Stat(out STATSTG stat, int flags)
        {
            stat = new STATSTG
            {
                cbSize = _entry.Size,
                type = 2,   // STGTY_STREAM
                pwcsName = (flags & 1) == 0 ? _entry.RelPath : null,
            };
        }

        public void Clone(out IStream stream)
        {
            var copy = new RemoteFileStream(_entry) { _position = _position };
            stream = copy;
        }

        public void Write(byte[] buffer, int count, IntPtr written)
            => throw new COMException(null, Unsupported);

        public void SetSize(long size) => throw new COMException(null, Unsupported);
        public void Commit(int flags) { }
        public void Revert() => throw new COMException(null, Unsupported);
        public void LockRegion(long offset, long count, int type) => throw new COMException(null, Unsupported);
        public void UnlockRegion(long offset, long count, int type) => throw new COMException(null, Unsupported);
    }

    // ---------------- Win32 ----------------

    private const uint GmemMoveable = 0x0002;

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(IntPtr reserved);

    [DllImport("ole32.dll")]
    private static extern int OleSetClipboard([MarshalAs(UnmanagedType.Interface)] IDataObject? data);

    [DllImport("ole32.dll")]
    private static extern int OleIsCurrentClipboard([MarshalAs(UnmanagedType.Interface)] IDataObject data);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);

    [DllImport("shell32.dll")]
    private static extern int SHCreateStdEnumFmtEtc(uint count, [In] FORMATETC[] formats, out IEnumFORMATETC enumerator);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "RegisterClipboardFormatW")]
    private static extern uint RegisterClipboardFormatW(string format);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr handle);
}
