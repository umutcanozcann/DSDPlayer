using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace DSDPlayer;

// Tanı araçları (kullanıcı ayarı değildir): --probe sürücü yoklaması, --dump sürücüsüz bayt dökümü.
static unsafe class Tools
{
    static readonly int[] Rates = { 2822400, 5644800, 11289600, 22579200 };

    public static int Probe()
    {
        var drivers = AsioDriver.Enumerate();
        Console.WriteLine($"ASIO drivers: {drivers.Count}");
        foreach (var d in drivers)
        {
            Console.WriteLine($"\n● {d.Name}  {d.Clsid:B}\n  {d.Dll}");
            var drv = AsioDriver.Create(d.Clsid, out string err);
            if (drv == null) { Console.WriteLine("  " + err); continue; }
            try
            {
                if (!drv.Init(AsioSession.SysHandle)) { Console.WriteLine($"  init failed: {drv.ErrorMessage}"); continue; }
                drv.GetChannels(out int ins, out int outs);
                drv.GetSampleRate(out double pcmRate);
                Console.WriteLine($"  name: {drv.DriverName} · version {drv.Version} · in {ins} · out {outs} · PCM {pcmRate} Hz");
                int g = drv.GetIoFormat(out int fmt0);
                Console.WriteLine($"  kAsioGetIoFormat → {AsioConst.ErrorName(g)} (format {fmt0})");
                int r = drv.SetIoFormat(AsioConst.kASIODSDFormat);
                Console.WriteLine($"  kAsioSetIoFormat(DSD) → {AsioConst.ErrorName(r)}");
                if (!AsioConst.FutureOk(r)) continue;
                try
                {
                    var ok = new List<string>();
                    foreach (int rate in Rates)
                        if (drv.CanSampleRate(rate) == AsioConst.ASE_OK) ok.Add(DsdTrack.RateName(rate));
                    Console.WriteLine($"  DSD rates: {(ok.Count > 0 ? string.Join(", ", ok) : "none")}");
                    foreach (int rate in Rates)
                    {
                        if (drv.CanSampleRate(rate) != AsioConst.ASE_OK) continue;
                        drv.SetSampleRate(rate);
                        drv.GetBufferSize(out int mn, out int mx, out int pf, out int gr);
                        AsioChannelInfo ci = default; ci.Channel = 0; ci.IsInput = 0;
                        drv.GetChannelInfo(&ci);
                        drv.GetLatencies(out int li, out int lo);
                        Console.WriteLine($"  {DsdTrack.RateName(rate),-7} buffer min {mn} / max {mx} / pref {pf} / step {gr} · " +
                                          $"out 0 type {AsioConst.TypeName(ci.Type)} · latency {lo}");
                    }
                }
                finally { drv.SetIoFormat(AsioConst.kASIOPCMFormat); }
            }
            finally { drv.Release(); }
        }

        // Zaman ölçümü: bufferSwitch aralığı, tampon boyunun bit (örnek) mi bayt mı olduğunu gösterir.
        Console.WriteLine("\nbufferSwitch measurement (DSD64, 2 ch, 0x69 silence pattern only, 3 s):");
        AsioSession? s = null;
        foreach (var d in drivers)
        {
            s = AsioSession.Open(d, 2822400, 2, out string err);
            if (s != null) break;
            Console.WriteLine($"  {d.Name}: {err}");
        }
        if (s == null) { Console.WriteLine("  No driver opened DSD64."); return 1; }
        try
        {
            Engine.SetupRing(2);
            Engine.ResetPositions();
            Engine.ProducerDone = 1;
            Engine.StampCap = 8192;
            Engine.Stamps = (long*)NativeMemory.Alloc(sizeof(long) * 8192);
            Engine.OnBuffer(0); Engine.OnBuffer(1);
            Engine.StampCount = 0;
            int r = s.Start();
            if (r != AsioConst.ASE_OK) { Console.WriteLine($"  start → {AsioConst.ErrorName(r)}"); return 1; }
            Thread.Sleep(3000);
            s.Stop();
            int n = Engine.StampCount;
            Engine.StampCap = 0;
            if (n < 3) { Console.WriteLine($"  only {n} callbacks arrived."); return 1; }
            double f = Stopwatch.Frequency;
            double total = (Engine.Stamps[n - 1] - Engine.Stamps[1]) / f;
            double avg = total / (n - 2);
            double mn = double.MaxValue, mx = 0;
            for (int i = 2; i < n; i++)
            {
                double dt = (Engine.Stamps[i] - Engine.Stamps[i - 1]) / f;
                mn = Math.Min(mn, dt); mx = Math.Max(mx, dt);
            }
            double impliedSamples = avg * s.Rate;
            Console.WriteLine($"  driver: {s.Name} · type {AsioConst.TypeName(s.SampleType)} · buffer {s.BufferSamples} · outputReady {(Engine.UseOutputReady ? "present" : "absent")}");
            Console.WriteLine($"  {n} callbacks · mean interval {avg * 1000:0.000} ms (min {mn * 1000:0.000} / max {mx * 1000:0.000})");
            Console.WriteLine($"  measured samples/buffer = {impliedSamples:0} · reported buffer = {s.BufferSamples} · ratio {impliedSamples / s.BufferSamples:0.000}");
            Console.WriteLine(Math.Abs(impliedSamples / s.BufferSamples - 1) < 0.05
                ? "  ✓ buffer size is in DSD samples (bits) → per-channel buffer/8 bytes is correct."
                : "  ✗ ratio is not 1 — buffer unit differs from expected!");
            Console.WriteLine($"  reset requests: {Engine.ResetRequest} · resyncs: {Engine.Resyncs}");
        }
        finally
        {
            s.Close();
        }
        return 0;
    }

    // --dump çıktı.bin [--lsb] [--buf N] dosyalar...  Gerçek okuyucu + halka + OnBuffer, sahte sürücü tamponuyla.
    public static int Dump(string[] args)
    {
        string? outPath = null; bool lsb = false; int buf = 4096;
        var paths = new List<string>();
        for (int i = 1; i < args.Length; i++)
        {
            if (outPath == null) { outPath = args[i]; continue; }
            if (args[i] == "--lsb") lsb = true;
            else if (args[i] == "--buf") buf = int.Parse(args[++i]);
            else paths.Add(args[i]);
        }
        if (outPath == null || paths.Count == 0) { Console.WriteLine("usage: --dump out.bin [--lsb] [--buf N] files"); return 2; }

        var tracks = new List<DsdTrack>();
        foreach (var p in Program.Collect(paths)) tracks.Add(DsdTrack.Parse(p));
        int nch = tracks[0].Channels, rate = tracks[0].SampleRate;

        Engine.SetupRing(nch);
        Engine.Channels = nch;
        Engine.BytesPerBuffer = buf / 8;
        Engine.TargetLsb = lsb;
        Engine.Idle = lsb ? (byte)0x96 : (byte)0x69;
        Engine.UseOutputReady = false;
        Engine.Flush = 0; Engine.Paused = 0;
        var bufs = (AsioBufferInfo*)NativeMemory.AllocZeroed((nuint)(sizeof(AsioBufferInfo) * nch));
        for (int c = 0; c < nch; c++)
        {
            bufs[c].Buf0 = (IntPtr)NativeMemory.Alloc((nuint)Engine.BytesPerBuffer);
            bufs[c].Buf1 = (IntPtr)NativeMemory.Alloc((nuint)Engine.BytesPerBuffer);
        }
        Engine.Buffers = bufs;
        Engine.ResetPositions();

        Player.SetTracks(tracks.ToArray());
        var prod = new Producer(0, 0, rate, nch);
        prod.Start();
        int bpb = Engine.BytesPerBuffer;
        long nbuf = 0;
        using (var fs = File.Create(outPath))
        {
            int idx = 0;
            var tmp = new byte[bpb];
            while (true)
            {
                while (Engine.Buffered < bpb && Engine.ProducerDone == 0) Thread.Sleep(1);
                if (Engine.ProducerDone != 0 && Engine.Buffered == 0) break;
                Engine.OnBuffer(idx);
                for (int c = 0; c < nch; c++)
                {
                    Marshal.Copy(idx == 0 ? bufs[c].Buf0 : bufs[c].Buf1, tmp, 0, bpb);
                    fs.Write(tmp, 0, bpb);
                }
                idx ^= 1; nbuf++;
            }
        }
        prod.Join();
        while (prod.Errors.TryDequeue(out var e)) Console.WriteLine("hata: " + e);
        Console.WriteLine($"buffer {nbuf} · channels {nch} · bytes/buffer/channel {bpb} · dropouts {Engine.Underruns} · next track {prod.NextIndex}");
        for (int i = 0; i < tracks.Count; i++)
            Console.WriteLine($"track {i} start {(prod.TrackStart[i] == long.MaxValue ? -1 : prod.TrackStart[i])} uzunluk {tracks[i].BytesPerChannel}");
        return 0;
    }

    public static int Info(string[] args)
    {
        int bad = 0;
        var paths = new List<string>(args[1..]);
        foreach (var f in Program.Collect(paths))
        {
            try
            {
                var t = DsdTrack.Parse(f);
                Console.WriteLine($"{t.Kind} {DsdTrack.RateName(t.SampleRate),-7} {t.Channels}ch {(t.LsbFirst ? "LSB" : "MSB")} {t.Seconds,8:0.0} s  {t.TrackNo,-5} {t.Title} | {t.Artist} | {t.Album}");
            }
            catch (Exception ex) { bad++; Console.WriteLine($"✗ {Path.GetFileName(f)}: {ex.Message}"); }
        }
        return bad > 0 ? 1 : 0;
    }

    // --keytest "2000:pause,4500:seek+10,6500:next,9000:prev,11000:seekto5,12000:stop" dosyalar
    // Arayüzün kullandığı komut yolunu (motor iş parçacığı + ASIO) penceresiz sınar.
    public static int KeyTest(string[] args)
    {
        var script = new Queue<(long ms, Command cmd, string name)>();
        foreach (var item in args[1].Split(','))
        {
            var kv = item.Split(':');
            string n = kv[1];
            Command c = n switch
            {
                "pause" => new Command(CmdKind.TogglePause),
                "next" => new Command(CmdKind.Next),
                "prev" => new Command(CmdKind.Prev),
                "stop" => new Command(CmdKind.Stop),
                "quit" => new Command(CmdKind.Quit),
                _ when n.StartsWith("seekto") => new Command(CmdKind.SeekTo, -1, double.Parse(n[6..])),
                _ when n.StartsWith("seek") => new Command(CmdKind.Seek, 0, double.Parse(n[4..])),
                _ when n.StartsWith("play") => new Command(CmdKind.Play, int.Parse(n[4..])),
                _ => throw new ArgumentException(n)
            };
            script.Enqueue((long.Parse(kv[0]), c, n));
        }
        var tracks = new List<DsdTrack>();
        foreach (var p in Program.Collect(new List<string>(args[2..]))) tracks.Add(DsdTrack.Parse(p));
        Player.SetTracks(tracks.ToArray());
        Player.StartEngine();
        var clock = Stopwatch.StartNew();
        Player.Send(new Command(CmdKind.Play, 0));
        bool seenPlaying = false;
        string last = "";
        while (clock.ElapsedMilliseconds < 120000)
        {
            while (script.Count > 0 && script.Peek().ms <= clock.ElapsedMilliseconds)
            {
                var (_, c, n) = script.Dequeue();
                if (c.Kind == CmdKind.SeekTo) c = c with { Track = Player.CurTrack };
                Console.WriteLine($"[{clock.ElapsedMilliseconds / 1000.0:0.0} s] command {n}");
                Player.Send(c);
            }
            while (Player.Messages.TryDequeue(out var m)) Console.WriteLine($"  {m.level}: {m.text.Replace('\n', ' ')}");
            bool playing = Player.Playing;
            if (playing) seenPlaying = true;
            int cur = Player.CurTrack;
            string st = playing && cur >= 0
                ? $"  track {cur + 1} · {Interlocked.Read(ref Player.PosBytes) / (double)Math.Max(1, Player.Bps):0} sn{(Player.PausedState ? " · paused" : "")}"
                : "  durdu";
            if (st != last) { Console.WriteLine(st); last = st; }
            if (seenPlaying && !playing && script.Count == 0) break;
            Thread.Sleep(50);
        }
        Console.WriteLine($"done in {clock.ElapsedMilliseconds / 1000.0:0.0} s · dropouts {Player.Underruns}");
        return Player.Shutdown(4000) ? 0 : 1;
    }
}
