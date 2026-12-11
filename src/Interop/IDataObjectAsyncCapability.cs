using System;
using System.Runtime.InteropServices;

namespace MoonlightWinUI;

/// <summary>剪贴板异步能力接口（OLE 可选扩展，Explorer 粘贴虚拟文件时会查）。</summary>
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
