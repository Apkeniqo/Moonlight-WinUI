using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace MoonlightWinUI;

/// <summary>
/// 剪贴板里的「虚拟文件」：只登记文件名/大小/时间，真正的字节在**粘贴时**才取
/// （延迟渲染，CFSTR_FILEDESCRIPTORW / CFSTR_FILECONTENTS）。
/// 主机推送的文件 offer 这样进剪贴板——不预先落盘，用户在资源管理器粘贴时
/// 才从主机下载到<em>用户选择的位置</em>。
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class VirtualFileDataObject : IDataObject, IDataObjectAsyncCapability
{
    private static readonly ushort FormatDescriptor = (ushort)RegisterClipboardFormatW("FileGroupDescriptorW");
    private static readonly ushort FormatContents = (ushort)RegisterClipboardFormatW("FileContents");

    private readonly List<(string Name, long Size, DateTime Modified)> _entries = new();
    private readonly Func<int, string> _materialize;
    private bool _asyncMode;

    /// <param name="materialize">
    /// 粘贴时按索引把某个文件下载到临时路径并返回该路径；失败返回空串。
    /// 资源管理器在后台线程同步调用，允许阻塞。
    /// </param>
    public VirtualFileDataObject(Func<int, string> materialize)
    {
        _materialize = materialize;
    }

    public void Add(string name, long size, DateTime modified) => _entries.Add((name, size, modified));

    public int Count => _entries.Count;

    /// <summary>放进系统剪贴板。不要 OleFlushClipboard（那会立刻要求全部内容）。</summary>
    public bool SetClipboard()
    {
        if (_entries.Count == 0)
        {
            return false;
        }

        try
        {
            // OLE 未初始化时 OleSetClipboard 会返回 CO_E_NOTINITIALIZED；重复调用无害
            OleInitialize(IntPtr.Zero);
            return OleSetClipboard(this) == 0;
        }
        catch
        {
            return false;
        }
    }

    // ---------------- IDataObject ----------------

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = new STGMEDIUM();

        if (format.cfFormat == (short)FormatDescriptor)
        {
            var handle = CreateFileGroupDescriptor();
            if (handle == IntPtr.Zero)
            {
                throw new COMException("GetData: descriptor alloc failed", unchecked((int)0x80040064));
            }

            medium.tymed = TYMED.TYMED_HGLOBAL;
            medium.unionmember = handle;
            medium.pUnkForRelease = null;
            return;
        }

        if (format.cfFormat == (short)FormatContents)
        {
            var index = format.lindex;
            if (index < 0 || index >= _entries.Count)
            {
                throw new COMException("GetData: bad index", unchecked((int)0x80040065));
            }

            var path = _materialize(index);
            if (string.IsNullOrEmpty(path) || !File.Exists(path) ||
                SHCreateStreamOnFileEx(path, StgmRead, FileAttributeNormal, false, IntPtr.Zero, out var stream) != 0)
            {
                throw new COMException("GetData: file unavailable", unchecked((int)0x80004005));
            }

            medium.tymed = TYMED.TYMED_ISTREAM;
            medium.unionmember = Marshal.GetComInterfaceForObject(stream, typeof(IStream));
            medium.pUnkForRelease = null;
            return;
        }

        throw new COMException("GetData: unsupported format", unchecked((int)0x80040069));
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium)
    {
        throw new COMException("GetDataHere: unsupported", unchecked((int)0x80040064));
    }

    public int QueryGetData(ref FORMATETC format)
    {
        if (format.cfFormat == (short)FormatDescriptor)
        {
            return (format.tymed & TYMED.TYMED_HGLOBAL) != 0 ? 0 : unchecked((int)0x80040069);
        }

        if (format.cfFormat == (short)FormatContents)
        {
            var ok = format.lindex >= 0 && format.lindex < _entries.Count &&
                     (format.tymed & TYMED.TYMED_ISTREAM) != 0;
            return ok ? 0 : unchecked((int)0x80040069);
        }

        return unchecked((int)0x80040069);   // DV_E_FORMATETC
    }

    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        formatOut = formatIn;
        return unchecked((int)0x80040066);   // DATA_S_SAMEFORMATETC
    }

    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release)
    {
        // 资源管理器不会往这里写数据；保留空实现满足接口
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET)
        {
            throw new COMException("EnumFormatEtc: only GET", unchecked((int)0x80040064));
        }

        var formats = new[]
        {
            new FORMATETC
            {
                cfFormat = (short)FormatDescriptor,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = TYMED.TYMED_HGLOBAL,
            },
            new FORMATETC
            {
                cfFormat = (short)FormatContents,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = 0,
                tymed = TYMED.TYMED_ISTREAM,
            },
        };

        var rc = SHCreateStdEnumFMTETC((uint)formats.Length, formats, out var enumerator);
        if (rc != 0 || enumerator is null)
        {
            throw new COMException("SHCreateStdEnumFMTETC failed", rc);
        }

        return enumerator;
    }

    public int DAdvise(ref FORMATETC formatetc, ADVF advf, IAdviseSink adviseSink, out int connection)
    {
        connection = 0;
        return unchecked((int)0x80040003);   // OLE_E_ADVISENOTSUPPORTED
    }

    public void DUnadvise(int connection)
    {
    }

    public int EnumDAdvise(out IEnumSTATDATA enumAdvise)
    {
        enumAdvise = null!;
        return unchecked((int)0x80040003);
    }

    // ---------------- IDataObjectAsyncCapability ----------------

    public void SetAsyncMode(bool fDoOpAsync) => _asyncMode = fDoOpAsync;
    public void GetAsyncMode(out bool pfIsOpAsync) => pfIsOpAsync = _asyncMode;
    public void StartOperation(IntPtr pbcReserved) { }
    public void InOperation(out bool pfInAsyncOp) => pfInAsyncOp = false;
    public void EndOperation(IntPtr hResult, IntPtr pbcReserved, uint dwEffects) { }

    // ---------------- CFSTR_FILEDESCRIPTORW ----------------

    private IntPtr CreateFileGroupDescriptor()
    {
        var descriptor = Marshal.SizeOf<FILEDESCRIPTORW>();
        var header = Marshal.SizeOf<int>();
        var total = header + descriptor * _entries.Count;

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
                var (name, size, modified) = _entries[i];
                var fd = new FILEDESCRIPTORW
                {
                    dwFlags = FdAttributes | FdCreateTime | FdWriteTime | FdSize,
                    dwFileAttributes = (uint)FileAttributes.Normal,
                    ftCreationTime = SafeFileTime(modified),
                    ftLastWriteTime = SafeFileTime(modified),
                    nFileSizeHigh = (uint)(size >> 32),
                    nFileSizeLow = (uint)(size & 0xFFFFFFFF),
                    cFileName = Truncate(name, 259),
                    cAlternateFileName = string.Empty,
                };

                Marshal.StructureToPtr(fd, ptr + header + i * descriptor, false);
            }
        }
        finally
        {
            GlobalUnlock(handle);
        }

        return handle;
    }

    private static long SafeFileTime(DateTime value)
    {
        try
        {
            return value.ToFileTimeUtc();
        }
        catch
        {
            return DateTime.Now.ToFileTimeUtc();
        }
    }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max];

    // ---------------- Win32 ----------------

    private const uint GmemMoveable = 0x0002;
    private const uint FdAttributes = 0x00000004;
    private const uint FdCreateTime = 0x00000010;
    private const uint FdWriteTime = 0x00000040;
    private const uint FdSize = 0x00000080;
    private const uint StgmRead = 0x00000000;
    private const uint FileAttributeNormal = 0x00000080;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FILEDESCRIPTORW
    {
        public uint dwFlags;
        public Guid clsid;
        public int sizelCx;
        public int sizelCy;
        public uint dwFileAttributes;
        public long ftCreationTime;
        public long ftLastAccessTime;
        public long ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string cFileName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string cAlternateFileName;
    }

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(IntPtr reserved);

    [DllImport("ole32.dll")]
    private static extern int OleSetClipboard(IDataObject dataObject);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string format);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr handle);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateStreamOnFileEx(
        string file, uint mode, uint attributes, bool create, IntPtr template,
        out IStream stream);

    [DllImport("shlwapi.dll")]
    private static extern int SHCreateStdEnumFMTETC(uint count, [In] FORMATETC[] formats, out IEnumFORMATETC enumerator);
}

/// <summary>剪贴板异步能力接口（OLE 可选扩展，资源管理器粘贴时会查）。</summary>
[ComImport]
[Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDataObjectAsyncCapability
{
    void SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool fDoOpAsync);
    void GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool pfIsOpAsync);
    void StartOperation(IntPtr pbcReserved);
    void InOperation([MarshalAs(UnmanagedType.Bool)] out bool pfInAsyncOp);
    void EndOperation(IntPtr hResult, IntPtr pbcReserved, uint dwEffects);
}
