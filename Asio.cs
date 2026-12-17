using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DSDPlayer;

// ASIO SDK (asio.h / iasiodrv.h) karşılıkları. Windows x64'te ASIO "long" = 32 bit.
static class AsioConst
{
    public const int ASE_OK = 0;
    public const int ASE_SUCCESS = 0x3f4847a0;      // ASIOFuture başarı dönüşü

    public const int kAsioSetIoFormat = 0x23111961;
    public const int kAsioGetIoFormat = 0x23111983;
    public const int kAsioCanDoIoFormat = 0x23112004;
    public const int kASIOPCMFormat = 0;
    public const int kASIODSDFormat = 1;

    public const int ASIOSTDSDInt8LSB1 = 32;        // 8 DSD örneği/bayt, ilk örnek LSB'de
    public const int ASIOSTDSDInt8MSB1 = 33;        // 8 DSD örneği/bayt, ilk örnek MSB'de
    public const int ASIOSTDSDInt8NER8 = 40;

    // asioMessage seçicileri
    public const int kAsioSelectorSupported = 1;
    public const int kAsioEngineVersion = 2;
    public const int kAsioResetRequest = 3;
    public const int kAsioBufferSizeChange = 4;
    public const int kAsioResyncRequest = 5;
    public const int kAsioLatenciesChanged = 6;
    public const int kAsioSupportsTimeInfo = 7;
    public const int kAsioSupportsTimeCode = 8;

    public static bool FutureOk(int r) => r == ASE_SUCCESS || r == ASE_OK;

    public static string ErrorName(int e) => e switch
    {
        ASE_OK => "ASE_OK",
        ASE_SUCCESS => "ASE_SUCCESS",
        -1000 => "ASE_NotPresent",
        -999 => "ASE_HWMalfunction",
        -998 => "ASE_InvalidParameter",
        -997 => "ASE_InvalidMode",
        -996 => "ASE_SPNotAdvancing",
        -995 => "ASE_NoClock",
        -994 => "ASE_NoMemory",
        _ => e.ToString()
    };

    public static string TypeName(int t) => t switch
    {
        ASIOSTDSDInt8LSB1 => "DSDInt8LSB1",
        ASIOSTDSDInt8MSB1 => "DSDInt8MSB1",
        ASIOSTDSDInt8NER8 => "DSDInt8NER8",
        16 => "Int16LSB",
        17 => "Int24LSB",
        18 => "Int32LSB",
        19 => "Float32LSB",
        _ => "type " + t
    };
}

[StructLayout(LayoutKind.Sequential)]
struct AsioBufferInfo
{
    public int IsInput;
    public int ChannelNum;
    public IntPtr Buf0;
    public IntPtr Buf1;
}

[StructLayout(LayoutKind.Sequential)]
unsafe struct AsioChannelInfo
{
    public int Channel;
    public int IsInput;
    public int IsActive;
    public int ChannelGroup;
    public int Type;
    public fixed byte Name[32];
}

[StructLayout(LayoutKind.Sequential)]
struct AsioCallbacks
{
    public IntPtr BufferSwitch;
    public IntPtr SampleRateDidChange;
    public IntPtr AsioMessage;
    public IntPtr BufferSwitchTimeInfo;
}

record AsioDriverEntry(string Name, Guid Clsid, string? Dll);

// IASIO vtable üzerinden doğrudan çağrı (IUnknown 0-2, IASIO 3-23).
unsafe sealed class AsioDriver
{
    [DllImport("ole32.dll")]
    static extern int CoCreateInstance(in Guid rclsid, IntPtr outer, uint ctx, in Guid riid, out IntPtr ppv);

    public readonly IntPtr Ptr;
    public readonly void** Vt;

    AsioDriver(IntPtr p) { Ptr = p; Vt = *(void***)p; }

    public static List<AsioDriverEntry> Enumerate()
    {
        var list = new List<AsioDriverEntry>();
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ASIO");
        if (root == null) return list;
        foreach (var sub in root.GetSubKeyNames())
        {
            using var k = root.OpenSubKey(sub);
            if (k?.GetValue("CLSID") is not string s || !Guid.TryParse(s, out var g)) continue;
            string? dll = null;
            using (var ip = Registry.ClassesRoot.OpenSubKey($@"CLSID\{g:B}\InprocServer32"))
                dll = ip?.GetValue(null) as string;
            list.Add(new AsioDriverEntry(sub, g, dll));
        }
        // Donanım sürücüleri önce; sanal/köprü sürücüler sona.
        string[] virt = { "jriver", "asio4all", "flexasio", "voicemeeter", "generic low latency", "asio2wasapi", "realtek asio" };
        list.Sort((a, b) =>
        {
            int va = Array.Exists(virt, v => a.Name.ToLowerInvariant().Contains(v)) ? 1 : 0;
            int vb = Array.Exists(virt, v => b.Name.ToLowerInvariant().Contains(v)) ? 1 : 0;
            return va != vb ? va - vb : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    // Aynı sürücü DLL'ini yüklemiş başka süreçler (DAC'ı tutan uygulama).
    public static List<string> Holders(string? dll)
    {
        var names = new List<string>();
        if (string.IsNullOrEmpty(dll)) return names;
        string file = System.IO.Path.GetFileName(dll);
        int self = Environment.ProcessId;
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            try
            {
                if (p.Id == self) continue;
                foreach (System.Diagnostics.ProcessModule m in p.Modules)
                    if (string.Equals(m.ModuleName, file, StringComparison.OrdinalIgnoreCase))
                    {
                        string n = p.ProcessName;
                        try { n = System.IO.Path.GetFileName(p.MainModule?.FileName ?? n); } catch { }
                        string? dir = null;
                        try { dir = System.IO.Path.GetDirectoryName(p.MainModule?.FileName); } catch { }
                        names.Add(dir != null && n.StartsWith("ASIOhost", StringComparison.OrdinalIgnoreCase) && dir.Contains("foobar", StringComparison.OrdinalIgnoreCase)
                            ? "foobar2000 (" + n + ")" : n);
                        break;
                    }
            }
            catch { }
            finally { p.Dispose(); }
        }
        return names;
    }

    public static AsioDriver? Create(Guid clsid, out string err)
    {
        // ASIO kuralı: arayüz kimliği = sınıf kimliği.
        int hr = CoCreateInstance(in clsid, IntPtr.Zero, 1 /*CLSCTX_INPROC_SERVER*/, in clsid, out IntPtr p);
        if (hr != 0 || p == IntPtr.Zero) { err = $"Could not create COM object (HRESULT 0x{hr:X8})"; return null; }
        err = "";
        return new AsioDriver(p);
    }

    public void Release() => ((delegate* unmanaged<IntPtr, uint>)Vt[2])(Ptr);
    public bool Init(IntPtr sysHandle) => ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt[3])(Ptr, sysHandle) != 0;

    public string DriverName
    {
        get
        {
            byte* b = stackalloc byte[256]; b[0] = 0;
            ((delegate* unmanaged<IntPtr, byte*, void>)Vt[4])(Ptr, b);
            return Marshal.PtrToStringAnsi((IntPtr)b) ?? "";
        }
    }

    public int Version => ((delegate* unmanaged<IntPtr, int>)Vt[5])(Ptr);

    public string ErrorMessage
    {
        get
        {
            byte* b = stackalloc byte[512]; b[0] = 0;
            ((delegate* unmanaged<IntPtr, byte*, void>)Vt[6])(Ptr, b);
            return Marshal.PtrToStringAnsi((IntPtr)b) ?? "";
        }
    }

    public int Start() => ((delegate* unmanaged<IntPtr, int>)Vt[7])(Ptr);
    public int Stop() => ((delegate* unmanaged<IntPtr, int>)Vt[8])(Ptr);

    public int GetChannels(out int numIn, out int numOut)
    {
        int i = 0, o = 0;
        int r = ((delegate* unmanaged<IntPtr, int*, int*, int>)Vt[9])(Ptr, &i, &o);
        numIn = i; numOut = o; return r;
    }

    public int GetLatencies(out int inLat, out int outLat)
    {
        int i = 0, o = 0;
        int r = ((delegate* unmanaged<IntPtr, int*, int*, int>)Vt[10])(Ptr, &i, &o);
        inLat = i; outLat = o; return r;
    }

    public int GetBufferSize(out int min, out int max, out int pref, out int gran)
    {
        int a = 0, b = 0, c = 0, d = 0;
        int r = ((delegate* unmanaged<IntPtr, int*, int*, int*, int*, int>)Vt[11])(Ptr, &a, &b, &c, &d);
        min = a; max = b; pref = c; gran = d; return r;
    }

    public int CanSampleRate(double rate) => ((delegate* unmanaged<IntPtr, double, int>)Vt[12])(Ptr, rate);

    public int GetSampleRate(out double rate)
    {
        double d = 0;
        int r = ((delegate* unmanaged<IntPtr, double*, int>)Vt[13])(Ptr, &d);
        rate = d; return r;
    }

    public int SetSampleRate(double rate) => ((delegate* unmanaged<IntPtr, double, int>)Vt[14])(Ptr, rate);

    public int GetChannelInfo(AsioChannelInfo* info) => ((delegate* unmanaged<IntPtr, AsioChannelInfo*, int>)Vt[18])(Ptr, info);

    public int CreateBuffers(AsioBufferInfo* infos, int numChannels, int bufferSize, AsioCallbacks* cb)
        => ((delegate* unmanaged<IntPtr, AsioBufferInfo*, int, int, AsioCallbacks*, int>)Vt[19])(Ptr, infos, numChannels, bufferSize, cb);

    public int DisposeBuffers() => ((delegate* unmanaged<IntPtr, int>)Vt[20])(Ptr);
    public int Future(int selector, void* opt) => ((delegate* unmanaged<IntPtr, int, void*, int>)Vt[22])(Ptr, selector, opt);
    public int OutputReady() => ((delegate* unmanaged<IntPtr, int>)Vt[23])(Ptr);

    // ASIOIoFormat = { long FormatType; char future[508]; } — 512 bayt
    public int SetIoFormat(int format)
    {
        byte* f = stackalloc byte[512];
        new Span<byte>(f, 512).Clear();
        *(int*)f = format;
        return Future(AsioConst.kAsioSetIoFormat, f);
    }

    public int GetIoFormat(out int format)
    {
        byte* f = stackalloc byte[512];
        new Span<byte>(f, 512).Clear();
        *(int*)f = -1;
        int r = Future(AsioConst.kAsioGetIoFormat, f);
        format = *(int*)f;
        return r;
    }
}
