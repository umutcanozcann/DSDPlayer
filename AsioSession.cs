using System;
using System.Runtime.InteropServices;

namespace DSDPlayer;

// Bir sürücünün yerel (native) DSD modunda, belirli hız ve kanal sayısıyla açılmış hâli.
unsafe sealed class AsioSession
{
    [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")] static extern IntPtr GetDesktopWindow();

    public required AsioDriver Drv { get; init; }
    public required string Name { get; init; }
    public required string DriverName { get; init; }
    public required int Rate { get; init; }
    public required int Channels { get; init; }
    public required int BufferSamples { get; init; }
    public required int SampleType { get; init; }
    public required int OutLatency { get; init; }
    public bool Fresh = true;                           // DAC bu oturumda DSD moduna yeni geçti

    AsioBufferInfo* _bufs;
    AsioCallbacks* _cbs;
    bool _started, _closed;

    public static IntPtr SysHandle
    {
        get
        {
            if (Player.OwnerHandle != IntPtr.Zero) return Player.OwnerHandle;
            IntPtr h = GetConsoleWindow();
            return h != IntPtr.Zero ? h : GetDesktopWindow();
        }
    }

    public double BufferSeconds => (double)BufferSamples / Rate;

    public static AsioSession? Open(AsioDriverEntry e, int rate, int nch, out string err)
    {
        var drv = AsioDriver.Create(e.Clsid, out err);
        if (drv == null) return null;

        bool ok = false;
        bool dsdSet = false;
        AsioBufferInfo* bufs = null;
        AsioCallbacks* cbs = null;
        try
        {
            if (!drv.Init(SysHandle))
            {
                string m = drv.ErrorMessage;
                err = $"init failed{(m.Length > 0 ? ": " + m : "")}";
                var h = AsioDriver.Holders(e.Dll);
                if (h.Count > 0) err += $" — driver is open in: {string.Join(", ", h)}; close that program";
                return null;
            }

            int r = drv.SetIoFormat(AsioConst.kASIODSDFormat);
            if (!AsioConst.FutureOk(r))
            {
                err = $"did not switch to DSD mode (kAsioSetIoFormat → {AsioConst.ErrorName(r)})";
                var h = AsioDriver.Holders(e.Dll);
                if (h.Count > 0) err += $" — driver is open in: {string.Join(", ", h)}; close that program";
                return null;
            }
            dsdSet = true;

            r = drv.CanSampleRate(rate);
            if (r != AsioConst.ASE_OK) { err = $"{DsdTrack.RateName(rate)} not supported ({AsioConst.ErrorName(r)})"; return null; }
            drv.GetSampleRate(out double cur);
            if (cur != rate)
            {
                r = drv.SetSampleRate(rate);
                if (r != AsioConst.ASE_OK) { err = $"{DsdTrack.RateName(rate)} could not be set ({AsioConst.ErrorName(r)})"; return null; }
            }

            drv.GetChannels(out _, out int outs);
            if (outs < nch) { err = $"not enough output channels ({outs} < {nch})"; return null; }

            int type = -1;
            for (int c = 0; c < nch; c++)
            {
                AsioChannelInfo ci = default;
                ci.Channel = c; ci.IsInput = 0;
                r = drv.GetChannelInfo(&ci);
                if (r != AsioConst.ASE_OK) { err = $"getChannelInfo({c}) → {AsioConst.ErrorName(r)}"; return null; }
                if (c == 0) type = ci.Type;
                else if (ci.Type != type) { err = "channels use different sample types"; return null; }
            }
            if (type != AsioConst.ASIOSTDSDInt8MSB1 && type != AsioConst.ASIOSTDSDInt8LSB1)
            { err = $"unsupported DSD sample type: {AsioConst.TypeName(type)}"; return null; }

            r = drv.GetBufferSize(out int bmin, out int bmax, out int pref, out int gran);
            if (r != AsioConst.ASE_OK) { err = $"getBufferSize → {AsioConst.ErrorName(r)}"; return null; }
            if (pref <= 0 || pref % 8 != 0) { err = $"buffer size is not a multiple of 8: {pref}"; return null; }

            bufs = (AsioBufferInfo*)NativeMemory.AllocZeroed((nuint)(sizeof(AsioBufferInfo) * nch));
            for (int c = 0; c < nch; c++) { bufs[c].IsInput = 0; bufs[c].ChannelNum = c; }
            cbs = Engine.MakeCallbacks();

            // Geri çağrı durumu createBuffers'tan önce hazır olmalı.
            Engine.Channels = nch;
            Engine.Buffers = bufs;
            Engine.BytesPerBuffer = pref / 8;           // 1 bit/örnek: tampon boyu örnek (bit) cinsinden
            Engine.TargetLsb = type == AsioConst.ASIOSTDSDInt8LSB1;
            Engine.Idle = Engine.TargetLsb ? (byte)0x96 : (byte)0x69;
            Engine.Driver = drv.Ptr;
            Engine.DriverVt = drv.Vt;
            Engine.UseOutputReady = false;
            Engine.Paused = 0; Engine.Flush = 0;
            Engine.ResetRequest = 0;

            r = drv.CreateBuffers(bufs, nch, pref, cbs);
            if (r != AsioConst.ASE_OK) { err = $"createBuffers → {AsioConst.ErrorName(r)}"; return null; }

            Engine.UseOutputReady = drv.OutputReady() == AsioConst.ASE_OK;
            drv.GetLatencies(out _, out int outLat);
            Engine.ResetRequest = 0;

            ok = true;
            err = "";
            return new AsioSession
            {
                Drv = drv, Name = e.Name, DriverName = drv.DriverName, Rate = rate, Channels = nch,
                BufferSamples = pref, SampleType = type, OutLatency = outLat, _bufs = bufs, _cbs = cbs
            };
        }
        finally
        {
            if (!ok)
            {
                if (dsdSet) drv.SetIoFormat(AsioConst.kASIOPCMFormat);
                drv.Release();
                if (bufs != null) NativeMemory.Free(bufs);
                if (cbs != null) NativeMemory.Free(cbs);
                Engine.Buffers = null;
            }
        }
    }

    public int Start()
    {
        int r = Drv.Start();
        _started = r == AsioConst.ASE_OK;
        return r;
    }

    public void Stop()
    {
        if (_started) Drv.Stop();
        _started = false;
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        Stop();
        Drv.DisposeBuffers();
        Drv.SetIoFormat(AsioConst.kASIOPCMFormat);      // DAC'ı başka uygulamalar için PCM'e geri al
        Drv.Release();
        Engine.Buffers = null;
        Engine.Driver = IntPtr.Zero;
        NativeMemory.Free(_bufs);
        NativeMemory.Free(_cbs);
    }
}
