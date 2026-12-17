using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace DSDPlayer;

// Gerçek zamanlı durum. ASIO geri çağrıları statik olmak zorunda; geri çağrı yolunda bellek ayırma yok.
static unsafe class Engine
{
    public const int RingBits = 23;                     // kanal başına 8 MB
    public const long RingSize = 1L << RingBits;
    public const long RingMask = RingSize - 1;

    public static int Channels;
    public static byte** Ring;                          // [RingChannels] → RingSize bayt
    static int RingChannels;
    public static long WritePos, ReadPos;               // mutlak bayt konumu (kanal başına)

    public static AsioBufferInfo* Buffers;
    public static int BytesPerBuffer;
    public static byte Idle = 0x69;                     // DSD sessizlik deseni (LSB1 sürücüde 0x96)
    public static bool TargetLsb;

    public static volatile int Paused, Flush, FlushAck, ProducerDone, ResetRequest;
    public static int LeadIn;                           // DSD moduna geçişte önce çalınacak sessiz tampon sayısı
    public static long Underruns, Callbacks, Resyncs;

    public static IntPtr Driver;
    public static void** DriverVt;
    public static bool UseOutputReady;

    public static long* Stamps;                         // yalnız --probe zaman ölçümü
    public static int StampCap, StampCount;

    public static readonly byte* BitRev = MakeBitRev();

    static byte* MakeBitRev()
    {
        byte* t = (byte*)NativeMemory.Alloc(256);
        for (int i = 0; i < 256; i++)
        {
            int v = i, r = 0;
            for (int b = 0; b < 8; b++) { r = (r << 1) | (v & 1); v >>= 1; }
            t[i] = (byte)r;
        }
        return t;
    }

    public static void SetupRing(int channels)
    {
        if (Ring != null && RingChannels == channels) return;
        FreeRing();
        RingChannels = channels;
        Ring = (byte**)NativeMemory.AllocZeroed((nuint)(sizeof(byte*) * channels));
        for (int c = 0; c < channels; c++) Ring[c] = (byte*)NativeMemory.Alloc((nuint)RingSize);
    }

    static void FreeRing()
    {
        if (Ring == null) return;
        for (int c = 0; c < RingChannels; c++) NativeMemory.Free(Ring[c]);
        NativeMemory.Free(Ring);
        Ring = null;
    }

    public static void ResetPositions()
    {
        Volatile.Write(ref ReadPos, 0);
        Volatile.Write(ref WritePos, 0);
        ProducerDone = 0;
    }

    public static long Buffered => Volatile.Read(ref WritePos) - Volatile.Read(ref ReadPos);

    // ---- ASIO geri çağrıları ----

    public static AsioCallbacks* MakeCallbacks()
    {
        var cb = (AsioCallbacks*)NativeMemory.AllocZeroed((nuint)sizeof(AsioCallbacks));
        cb->BufferSwitch = (IntPtr)(delegate* unmanaged<int, int, void>)&CbBufferSwitch;
        cb->SampleRateDidChange = (IntPtr)(delegate* unmanaged<double, void>)&CbSampleRateDidChange;
        cb->AsioMessage = (IntPtr)(delegate* unmanaged<int, int, IntPtr, double*, int>)&CbAsioMessage;
        cb->BufferSwitchTimeInfo = (IntPtr)(delegate* unmanaged<IntPtr, int, int, IntPtr>)&CbBufferSwitchTimeInfo;
        return cb;
    }

    [UnmanagedCallersOnly]
    static void CbBufferSwitch(int index, int directProcess) => OnBuffer(index);

    [UnmanagedCallersOnly]
    static IntPtr CbBufferSwitchTimeInfo(IntPtr timeInfo, int index, int directProcess)
    {
        OnBuffer(index);
        return timeInfo;
    }

    [UnmanagedCallersOnly]
    static void CbSampleRateDidChange(double rate) => ResetRequest = 1;

    [UnmanagedCallersOnly]
    static int CbAsioMessage(int selector, int value, IntPtr message, double* opt)
    {
        switch (selector)
        {
            case AsioConst.kAsioSelectorSupported:
                return value is AsioConst.kAsioEngineVersion or AsioConst.kAsioResetRequest
                    or AsioConst.kAsioBufferSizeChange or AsioConst.kAsioResyncRequest
                    or AsioConst.kAsioLatenciesChanged ? 1 : 0;
            case AsioConst.kAsioEngineVersion: return 2;
            case AsioConst.kAsioResetRequest: ResetRequest = 1; return 1;
            case AsioConst.kAsioBufferSizeChange: ResetRequest = 1; return 1;
            case AsioConst.kAsioResyncRequest: Interlocked.Increment(ref Resyncs); return 1;
            case AsioConst.kAsioLatenciesChanged: return 1;
            default: return 0;          // TimeInfo/TimeCode istemiyoruz
        }
    }

    // Halka tampondan sürücü tamponuna birebir kopya. Veri yoksa DSD sessizlik deseni.
    public static void OnBuffer(int index)
    {
        Callbacks++;
        if (Stamps != null && StampCount < StampCap) Stamps[StampCount++] = Stopwatch.GetTimestamp();

        int n = BytesPerBuffer, nch = Channels;
        if (Flush != 0) { FillIdle(index, 0); FlushAck = 1; }
        else if (LeadIn > 0) { LeadIn--; FillIdle(index, 0); }
        else if (Paused != 0) FillIdle(index, 0);
        else
        {
            long r = ReadPos;
            long avail = Volatile.Read(ref WritePos) - r;
            int take = (int)Math.Min(avail, n);
            if (take > 0)
            {
                long off = r & RingMask;
                int first = (int)Math.Min(take, RingSize - off);
                for (int c = 0; c < nch; c++)
                {
                    byte* dst = (byte*)(index == 0 ? Buffers[c].Buf0 : Buffers[c].Buf1);
                    byte* src = Ring[c];
                    Buffer.MemoryCopy(src + off, dst, first, first);
                    if (take > first) Buffer.MemoryCopy(src, dst + first, take - first, take - first);
                }
            }
            if (take < n)
            {
                FillIdle(index, take);
                if (ProducerDone == 0) Underruns++;
            }
            Volatile.Write(ref ReadPos, r + take);
        }

        if (UseOutputReady) ((delegate* unmanaged<IntPtr, int>)DriverVt[23])(Driver);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void FillIdle(int index, int from)
    {
        int len = BytesPerBuffer - from;
        for (int c = 0; c < Channels; c++)
        {
            byte* dst = (byte*)(index == 0 ? Buffers[c].Buf0 : Buffers[c].Buf1);
            NativeMemory.Fill(dst + from, (nuint)len, Idle);
        }
    }
}

// Dosyaları halka tampona yazan iş parçacığı. Aynı hız/kanal sayısındaki ardışık parçalar boşluksuz (gapless) akar.
unsafe sealed class Producer
{
    const int MaxTracks = 1 << 16;
    readonly long _startOffset;
    readonly int _rate, _nch;
    readonly Thread _th;
    volatile bool _stop;
    readonly byte** _dst;

    public readonly int StartIndex;
    public readonly long[] TrackStart;          // parçanın halka tampondaki mutlak başlangıcı
    public volatile int LastStarted;
    public int NextIndex;                       // akışın durduğu (çalınmamış) ilk parça
    public readonly ConcurrentQueue<string> Errors = new();

    // Liste her parçada Player.Tracks'tan yeniden okunur: çalarken sona eklenen parçalar da boşluksuz akar.
    public Producer(int startIndex, long startOffset, int rate, int nch)
    {
        StartIndex = startIndex; _startOffset = startOffset; _rate = rate; _nch = nch;
        TrackStart = new long[MaxTracks];
        Array.Fill(TrackStart, long.MaxValue);
        LastStarted = startIndex;
        NextIndex = startIndex;
        _dst = (byte**)NativeMemory.AllocZeroed((nuint)(sizeof(byte*) * nch));
        _th = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "DSD okuyucu" };
    }

    public void Start() => _th.Start();

    public void Stop()
    {
        _stop = true;
        _th.Join();
    }

    public void Join() => _th.Join();

    void Loop()
    {
        try
        {
            int t = StartIndex;
            for (; !_stop; t++)
            {
                var list = Player.Tracks;
                if (t >= list.Length || t >= MaxTracks) break;
                var tr = list[t];
                if (tr.SampleRate != _rate || tr.Channels != _nch) { if (t == StartIndex) t++; break; }
                long off = t == StartIndex ? _startOffset : 0;
                DsdReader reader;
                try { reader = new DsdReader(tr, off); }
                catch (Exception ex) { Errors.Enqueue($"{tr.Title}: {ex.Message}"); continue; }
                using (reader)
                {
                    Volatile.Write(ref TrackStart[t], Volatile.Read(ref Engine.WritePos) - off);
                    LastStarted = t;
                    bool rev = tr.LsbFirst != Engine.TargetLsb;
                    while (!_stop)
                    {
                        long w = Engine.WritePos;
                        long free = Engine.RingSize - (w - Volatile.Read(ref Engine.ReadPos));
                        if (free < 65536) { Thread.Sleep(3); continue; }
                        long ro = w & Engine.RingMask;
                        int n = (int)Math.Min(Math.Min(free, Engine.RingSize - ro), 1 << 18);
                        for (int c = 0; c < _nch; c++) _dst[c] = Engine.Ring[c] + ro;
                        int got;
                        try { got = reader.Read(_dst, n); }
                        catch (Exception ex) { Errors.Enqueue($"{tr.Title}: {ex.Message}"); break; }
                        if (got <= 0) break;
                        if (rev)
                        {
                            // DSF (LSB ilk) ↔ sürücü (MSB ilk): yalnız bit sırası çevrilir, örnek değeri aynıdır.
                            byte* tab = Engine.BitRev;
                            for (int c = 0; c < _nch; c++)
                            {
                                byte* p = _dst[c];
                                for (int i = 0; i < got; i++) p[i] = tab[p[i]];
                            }
                        }
                        Volatile.Write(ref Engine.WritePos, w + got);
                    }
                }
            }
            NextIndex = t;
        }
        finally
        {
            NativeMemory.Free(_dst);
            Engine.ProducerDone = 1;
        }
    }

    public int TrackAt(long readPos)
    {
        int last = LastStarted, best = StartIndex;
        for (int i = StartIndex; i <= last && i < TrackStart.Length; i++)
            if (Volatile.Read(ref TrackStart[i]) <= readPos) best = i;
        return best;
    }
}
