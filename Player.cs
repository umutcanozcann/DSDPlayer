using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace DSDPlayer;

enum CmdKind { Play, TogglePause, Next, Prev, Seek, SeekTo, Stop, Quit }

// Play/SeekTo: Track + Seconds (mutlak). Seek: Seconds (göreli).
readonly record struct Command(CmdKind Kind, int Track = 0, double Seconds = 0);

enum MsgLevel { Info, Error, Alert }

// Çalma motoru: tüm ASIO çağrıları tek bir STA iş parçacığında yapılır; arayüz komut gönderir, durumu okur.
static class Player
{
    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
    [DllImport("user32.dll")] static extern bool PeekMessageW(out MSG m, IntPtr h, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern bool TranslateMessage(in MSG m);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(in MSG m);

    // Çalma listesi: yalnız sona ekleme ya da tümden değiştirme (dizinler kararlı kalır). Dizi her seferinde yenilenir.
    static DsdTrack[] s_tracks = Array.Empty<DsdTrack>();
    public static DsdTrack[] Tracks => Volatile.Read(ref s_tracks);
    public static void SetTracks(DsdTrack[] t) => Volatile.Write(ref s_tracks, t);

    static readonly BlockingCollection<Command> s_cmds = new();
    public static readonly ConcurrentQueue<(MsgLevel level, string text)> Messages = new();

    public static IntPtr OwnerHandle;           // ASIO init için pencere tutamacı

    // Durum (motor yazar, arayüz okur)
    public static volatile int CurTrack = -1;
    public static volatile bool Playing;
    public static volatile bool PausedState;
    public static long PosBytes;                // parça içi konum (kanal başına bayt)
    public static volatile int Bps;             // kanal başına bayt/sn
    public static volatile string Format = "";
    public static volatile string DriverName = "";
    public static long Underruns => Interlocked.Read(ref Engine.Underruns);

    static string? s_preferred;                 // son başarılı sürücü; önce o denenir
    static Thread? s_thread;

    readonly record struct Outcome(int Next, long Offset, bool Stop, bool Quit, bool Reopen);

    public static void Send(Command c) => s_cmds.Add(c);

    static void Post(MsgLevel l, string t) => Messages.Enqueue((l, t));

    static DsdTrack? At(int i)
    {
        var a = Tracks;
        return i >= 0 && i < a.Length ? a[i] : null;
    }

    public static void StartEngine()
    {
        s_thread = new Thread(EngineLoop) { IsBackground = true, Name = "ASIO motoru" };
        s_thread.SetApartmentState(ApartmentState.STA);
        s_thread.Start();
    }

    public static bool Shutdown(int timeoutMs)
    {
        if (s_thread == null) return true;
        Send(new Command(CmdKind.Quit));
        return s_thread.Join(timeoutMs);
    }

    static void Pump()
    {
        while (PeekMessageW(out var m, IntPtr.Zero, 0, 0, 1 /*PM_REMOVE*/))
        {
            TranslateMessage(in m);
            DispatchMessageW(in m);
        }
    }

    static void EngineLoop()
    {
        AsioSession? s = null;
        try
        {
            while (true)
            {
                Pump();
                if (!s_cmds.TryTake(out var c, 30)) continue;
                switch (c.Kind)
                {
                    case CmdKind.Quit:
                        return;
                    case CmdKind.Play:
                        if (At(c.Track) is not { } t) break;
                        bool quit = PlayFrom(ref s, c.Track, (long)(Math.Max(0, c.Seconds) * t.BytesPerSecond));
                        s?.Close(); s = null;           // durunca DAC PCM'e döner
                        Playing = false; PausedState = false; CurTrack = -1;
                        Interlocked.Exchange(ref PosBytes, 0);
                        if (quit) return;
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Post(MsgLevel.Alert, "Motor hatası: " + ex.Message);
        }
        finally
        {
            s?.Close();
            Playing = false;
        }
    }

    // Parçaları sırayla çalar; durdurulunca ya da liste bitince döner. true = çıkış istendi.
    static bool PlayFrom(ref AsioSession? s, int ti, long off)
    {
        var drivers = AsioDriver.Enumerate();
        if (drivers.Count == 0) { Post(MsgLevel.Alert, "No ASIO driver installed."); return false; }
        int resetCount = 0;
        Playing = true;
        while (At(ti) is { } tr)
        {
            if (s == null || s.Rate != tr.SampleRate || s.Channels != tr.Channels)
            {
                s?.Close();
                s = OpenAny(drivers, tr);
                if (s == null) return false;
            }
            Engine.SetupRing(s.Channels);
            var o = RunSession(s, ti, off);
            if (o.Quit) return true;
            if (o.Stop) return false;
            if (o.Reopen)
            {
                s.Close(); s = null;
                if (++resetCount > 20) { Post(MsgLevel.Alert, "Driver keeps requesting resets; playback stopped."); return false; }
            }
            ti = o.Next; off = o.Offset;
        }
        return false;
    }

    static AsioSession? OpenAny(List<AsioDriverEntry> drivers, DsdTrack tr)
    {
        var order = new List<AsioDriverEntry>(drivers);
        if (s_preferred != null)
        {
            int i = order.FindIndex(d => d.Name == s_preferred);
            if (i > 0) { var d = order[i]; order.RemoveAt(i); order.Insert(0, d); }
        }

        var reasons = new List<string>();
        foreach (var d in order)
        {
            var s = AsioSession.Open(d, tr.SampleRate, tr.Channels, out string err);
            if (s != null)
            {
                s_preferred = d.Name;
                DriverName = d.Name;
                Format = $"{DsdTrack.RateName(s.Rate)} · {s.Channels} ch · native DSD · {AsioConst.TypeName(s.SampleType)} · buffer {s.BufferSeconds * 1000:0.0} ms";
                Post(MsgLevel.Info, $"{d.Name}: {DsdTrack.RateName(s.Rate)} ({s.Rate} Hz) native DSD");
                return s;
            }
            reasons.Add($"• {d.Name}: {err}");
        }
        Post(MsgLevel.Alert, $"{tr.Title}\n{DsdTrack.RateName(tr.SampleRate)} / {tr.Channels} ch: native DSD could not be opened.\n\n{string.Join("\n", reasons)}");
        return null;
    }

    static void WaitPrefill(long bytes)
    {
        var sw = Stopwatch.StartNew();
        while (Engine.Buffered < bytes && Engine.ProducerDone == 0 && sw.ElapsedMilliseconds < 5000)
            Thread.Sleep(2);
    }

    static void FlushHandshake(AsioSession s)
    {
        Engine.FlushAck = 0;
        Engine.Flush = 1;
        int limit = Math.Max(300, (int)(s.BufferSeconds * 4000));
        var sw = Stopwatch.StartNew();
        while (Engine.FlushAck == 0 && sw.ElapsedMilliseconds < limit) Thread.Sleep(1);
    }

    static (int track, long off) Position(Producer p)
    {
        long r = Volatile.Read(ref Engine.ReadPos);
        int i = p.TrackAt(r);
        long start = Volatile.Read(ref p.TrackStart[i]);
        long off = start == long.MaxValue ? 0 : Math.Max(0, r - start);
        return (i, off);
    }

    static Outcome RunSession(AsioSession s, int ti, long off)
    {
        int bps = s.Rate / 8;
        Bps = bps;
        Engine.Flush = 0; Engine.Paused = 0; PausedState = false;
        Engine.ResetPositions();
        var prod = new Producer(ti, off, s.Rate, s.Channels);
        prod.Start();
        WaitPrefill(Math.Min(Engine.RingSize / 2, bps));

        // DAC PCM'den DSD'ye geçerken kilitlenene kadar ilk ses kaybolmasın: yalnız ilk açılışta ~0,5 sn sessizlik deseni.
        Engine.LeadIn = s.Fresh ? (int)Math.Ceiling(0.5 / s.BufferSeconds) + 2 : 0;
        s.Fresh = false;

        // İlk iki yarım tamponu önceden doldur (geri çağrı kodunu da JIT'ler).
        Engine.OnBuffer(0);
        Engine.OnBuffer(1);
        int r = s.Start();
        if (r != AsioConst.ASE_OK)
        {
            prod.Stop();
            Post(MsgLevel.Alert, $"ASIO start failed: {AsioConst.ErrorName(r)}");
            return new Outcome(ti, off, true, false, false);
        }

        while (true)
        {
            Pump();
            while (prod.Errors.TryDequeue(out var e)) Post(MsgLevel.Error, e);

            if (Engine.ResetRequest != 0)
            {
                var (cti, coff) = Position(prod);
                prod.Stop(); s.Stop();
                Post(MsgLevel.Info, "Driver requested a reset; reopened at the same position.");
                return new Outcome(cti, coff, false, false, true);
            }

            int jump = -1; long jumpOff = 0;
            while (jump < 0 && s_cmds.TryTake(out var c))
            {
                var (cti, coff) = Position(prod);
                switch (c.Kind)
                {
                    case CmdKind.TogglePause:
                        Engine.Paused ^= 1; PausedState = Engine.Paused != 0; break;
                    case CmdKind.Next:
                        jump = cti + 1; break;
                    case CmdKind.Prev:
                        jump = coff > 3L * bps || cti == 0 ? cti : cti - 1; break;
                    case CmdKind.Seek:
                        jump = cti; jumpOff = Math.Max(0, coff + (long)(c.Seconds * bps));
                        if (At(cti) is { } ct && jumpOff >= ct.BytesPerChannel) { jump = cti + 1; jumpOff = 0; }
                        break;
                    case CmdKind.SeekTo:
                    case CmdKind.Play:
                        if (At(c.Track) is not { } jt) break;
                        jump = c.Track;
                        jumpOff = Math.Clamp((long)(c.Seconds * jt.BytesPerSecond), 0, Math.Max(0, jt.BytesPerChannel - 1));
                        break;
                    case CmdKind.Stop:
                    case CmdKind.Quit:
                        FlushHandshake(s);
                        prod.Stop(); s.Stop();
                        Engine.Flush = 0;
                        return new Outcome(0, 0, c.Kind == CmdKind.Stop, c.Kind == CmdKind.Quit, false);
                }
            }

            if (jump >= 0)
            {
                FlushHandshake(s);
                prod.Stop();
                var nt = At(jump);
                if (nt == null) { s.Stop(); Engine.Flush = 0; return new Outcome(jump, 0, true, false, false); }
                if (nt.SampleRate != s.Rate || nt.Channels != s.Channels)
                {
                    s.Stop(); Engine.Flush = 0;
                    return new Outcome(jump, jumpOff, false, false, false);
                }
                Engine.ResetPositions();
                prod = new Producer(jump, jumpOff, s.Rate, s.Channels);
                prod.Start();
                WaitPrefill(Math.Min(Engine.RingSize / 2, bps / 2));
                CurTrack = jump;
                Interlocked.Exchange(ref PosBytes, jumpOff);
                Engine.Paused = 0; PausedState = false;
                Engine.Flush = 0;
                continue;
            }

            if (Engine.ProducerDone != 0 && Engine.Buffered == 0)
            {
                // Son baytlar sürücü tamponunda; çalınıp bitmesini bekle.
                int ms = (int)(2 * s.BufferSeconds * 1000 + s.OutLatency * 1000.0 / s.Rate) + 30;
                Thread.Sleep(ms);
                s.Stop();
                prod.Join();
                return new Outcome(prod.NextIndex, 0, false, false, false);
            }

            var (pti, poff) = Position(prod);
            CurTrack = pti;
            Interlocked.Exchange(ref PosBytes, poff);
            Thread.Sleep(15);
        }
    }
}
