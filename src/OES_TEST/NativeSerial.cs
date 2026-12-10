using System;
using System.Runtime.InteropServices;
using System.Text;
using Aqst.OesSpectrometer.Models;

namespace OesTest;

/// <summary>
/// Reads a discovery handle's serial number straight from <c>UserApplication.dll</c>. The SDK only reports a
/// serial once a handle is attached to a wrapper, and closing a wrapper closes its handle — so finding "which
/// handle is which unit" through the SDK costs every handle that turns out to be the wrong one. Re-opening it
/// is not an option while anything else is streaming: the native DLL lets one process open a device twice,
/// and doing so stalls the handle already in use; closing the second one hangs it for good.
/// </summary>
internal static class NativeSerial
{
    [DllImport("UserApplication.dll", EntryPoint = "UAI_SpectrometerGetSerialNumber", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint GetSerialNumber(IntPtr handle, byte[] serial);

    public static string? Read(OpenedHandle handle)
    {
        var buffer = new byte[16];
        try
        {
            return GetSerialNumber(handle.Handle, buffer) == 0
                ? Encoding.ASCII.GetString(buffer).TrimEnd('\0').Trim()
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
