using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DSDPlayer;

enum DsdContainer { Dsf, Dff }

sealed class DsdTrack
{
    public required string Path { get; init; }
    public required DsdContainer Kind { get; init; }
    public required int Channels { get; init; }
    public required int SampleRate { get; init; }       // kanal başına DSD bit hızı (2822400 = DSD64)
    public required long BytesPerChannel { get; init; } // çalınacak ses baytı (kanal başına)
    public required long DataOffset { get; init; }
    public required int BlockSize { get; init; }        // DSF: kanal başına blok; DFF: 1 (bayt aralıklı)
    public required bool LsbFirst { get; init; }        // DSF bits=1 → LSB ilk; DFF ve DSF bits=8 → MSB ilk

    public string? TagTitle { get; init; }
    public string? Artist { get; init; }
    public string? Album { get; init; }
    public string? TrackNo { get; init; }

    public string Title => string.IsNullOrWhiteSpace(TagTitle) ? System.IO.Path.GetFileNameWithoutExtension(Path) : TagTitle!;
    public double Seconds => BytesPerChannel * 8.0 / SampleRate;
    public int BytesPerSecond => SampleRate / 8;

    public static string RateName(int rate)
    {
        if (rate % 44100 == 0) return "DSD" + rate / 44100;
        if (rate % 48000 == 0) return "DSD" + rate / 48000 + "(48k)";
        return rate + " Hz";
    }

    public static bool IsDsdFile(string path)
    {
        string e = System.IO.Path.GetExtension(path).ToLowerInvariant();
        return e == ".dsf" || e == ".dff";
    }

    public static DsdTrack Parse(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var r = new BinaryReader(fs);
        string id = Id(r);
        if (id == "DSD ") return ParseDsf(path, fs, r);
        if (id == "FRM8") return ParseDff(path, fs, r);
        throw new InvalidDataException("Not a DSF/DFF file");
    }

    static string Id(BinaryReader r) => Encoding.ASCII.GetString(r.ReadBytes(4));

    // DSF (Sony) — küçük endian. DSD chunk → fmt chunk → data chunk → (ID3).
    static DsdTrack ParseDsf(string path, FileStream fs, BinaryReader r)
    {
        long dsdSize = r.ReadInt64();
        r.ReadInt64();                          // toplam dosya boyu
        long metaPtr = r.ReadInt64();           // ID3v2 etiketinin konumu (0 = yok)
        fs.Position = dsdSize;
        if (Id(r) != "fmt ") throw new InvalidDataException("DSF fmt chunk not found");
        long fmtSize = r.ReadInt64();
        r.ReadUInt32();                         // format version
        uint formatId = r.ReadUInt32();
        r.ReadUInt32();                         // channel type
        uint nch = r.ReadUInt32();
        uint fs_ = r.ReadUInt32();
        uint bits = r.ReadUInt32();
        ulong sampleCount = r.ReadUInt64();
        uint blockSize = r.ReadUInt32();
        if (formatId != 0) throw new InvalidDataException("DSF format id not supported: " + formatId);
        if (bits != 1 && bits != 8) throw new InvalidDataException("DSF bits per sample invalid: " + bits);
        if (nch < 1 || nch > 8) throw new InvalidDataException("DSF channel count invalid: " + nch);
        if (blockSize == 0 || blockSize > 65536) throw new InvalidDataException("DSF block size invalid: " + blockSize);
        if (fs_ == 0) throw new InvalidDataException("DSF sample rate is 0");

        fs.Position = dsdSize + fmtSize;
        if (Id(r) != "data") throw new InvalidDataException("DSF data chunk not found");
        long dataChunk = r.ReadInt64();
        long dataOff = fs.Position;
        long dataBytes = Math.Min(dataChunk - 12, fs.Length - dataOff);
        // Son blok 0x00 ile doldurulmuştur; çalınacak uzunluk sample count'tan gelir.
        long perCh = (long)(sampleCount / 8);
        long availPerCh = dataBytes / ((long)blockSize * nch) * blockSize
                          + Math.Min(blockSize, dataBytes % ((long)blockSize * nch) / nch);
        perCh = Math.Min(perCh, Math.Max(0, availPerCh));

        var tag = metaPtr > 0 && metaPtr < fs.Length ? Tags.ReadId3(fs, metaPtr) : new Tags();

        return new DsdTrack
        {
            Path = path, Kind = DsdContainer.Dsf, Channels = (int)nch, SampleRate = (int)fs_,
            BytesPerChannel = perCh, DataOffset = dataOff, BlockSize = (int)blockSize, LsbFirst = bits == 1,
            TagTitle = tag.Title, Artist = tag.Artist, Album = tag.Album, TrackNo = tag.Track
        };
    }

    // DSDIFF (Philips) — büyük endian, 64 bit chunk boyları, chunk'lar çift uzunluğa yastıklı.
    static DsdTrack ParseDff(string path, FileStream fs, BinaryReader r)
    {
        long frmSize = (long)BE64(r);
        if (Id(r) != "DSD ") throw new InvalidDataException("DFF form type is not DSD");
        long end = Math.Min(12 + frmSize, fs.Length);
        long pos = 16;
        int rate = 0, nch = 0; long dataOff = -1, dataSize = 0; string cmpr = "DSD ";
        bool dst = false;
        var tag = new Tags();

        while (pos + 12 <= end)
        {
            fs.Position = pos;
            string cid = Id(r);
            long size = (long)BE64(r);
            long body = pos + 12;
            if (size < 0) break;
            switch (cid)
            {
                case "PROP":
                    fs.Position = body;
                    if (Id(r) != "SND ") break;
                    long p = body + 4, pend = Math.Min(body + size, end);
                    while (p + 12 <= pend)
                    {
                        fs.Position = p;
                        string sid = Id(r);
                        long ssize = (long)BE64(r);
                        if (ssize < 0 || ssize > pend - p - 12) break;
                        switch (sid)
                        {
                            case "FS  ": rate = (int)BE32(r); break;
                            case "CHNL": nch = BE16(r); break;
                            case "CMPR": cmpr = Id(r); break;
                        }
                        p += 12 + ssize + (ssize & 1);
                    }
                    break;
                case "DSD ":
                    dataOff = body;
                    dataSize = Math.Min(size, fs.Length - body);
                    break;
                case "DST ":
                    dst = true;
                    break;
                case "ID3 ":
                    tag = Tags.ReadId3(fs, body);
                    break;
                case "DIIN":
                    long q = body, qend = Math.Min(body + size, end);
                    while (q + 12 <= qend)
                    {
                        fs.Position = q;
                        string did = Id(r);
                        long dsize = (long)BE64(r);
                        if (dsize < 0 || dsize > qend - q - 12) break;      // DIIN içi bozuk boy
                        if ((did == "DITI" || did == "DIAR") && dsize >= 4 && dsize < 4096)
                        {
                            int len = (int)Math.Min(BE32(r), dsize - 4);
                            string txt = Encoding.Latin1.GetString(r.ReadBytes(len)).TrimEnd('\0', ' ');
                            if (did == "DITI") tag.Title ??= txt; else tag.Artist ??= txt;
                        }
                        q += 12 + dsize + (dsize & 1);
                    }
                    break;
            }
            pos = body + size + (size & 1);
        }

        if (dst || cmpr != "DSD ")
            throw new InvalidDataException("DST-compressed DFF is not supported (not raw DSD)");
        if (rate <= 0) throw new InvalidDataException("DFF FS chunk bulunamadı");
        if (nch < 1 || nch > 8) throw new InvalidDataException("DFF channel count invalid: " + nch);
        if (dataOff < 0) throw new InvalidDataException("DFF DSD data chunk not found");

        return new DsdTrack
        {
            Path = path, Kind = DsdContainer.Dff, Channels = nch, SampleRate = rate,
            BytesPerChannel = dataSize / nch, DataOffset = dataOff, BlockSize = 1, LsbFirst = false,
            TagTitle = tag.Title, Artist = tag.Artist, Album = tag.Album, TrackNo = tag.Track
        };
    }

    static ulong BE64(BinaryReader r) { var b = r.ReadBytes(8); return System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(b); }
    static uint BE32(BinaryReader r) { var b = r.ReadBytes(4); return System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(b); }
    static ushort BE16(BinaryReader r) { var b = r.ReadBytes(2); return System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(b); }
}

// ID3v2.3 / 2.4 metin çerçeveleri (TIT2, TPE1, TALB, TRCK). Bozuk etikette sessizce boş döner.
sealed class Tags
{
    public string? Title, Artist, Album, Track;

    public static Tags ReadId3(FileStream fs, long offset)
    {
        var t = new Tags();
        try
        {
            fs.Position = offset;
            var h = new byte[10];
            if (fs.Read(h, 0, 10) != 10 || h[0] != 'I' || h[1] != 'D' || h[2] != '3') return t;
            int ver = h[3];
            if (ver < 3 || ver > 4) return t;
            int size = Syncsafe(h, 6);
            if (size <= 0 || size > 16 << 20) return t;
            var b = new byte[size];
            if (fs.Read(b, 0, size) != size) return t;
            int p = 0;
            if ((h[5] & 0x40) != 0)             // genişletilmiş başlık
                p += ver == 4 ? Syncsafe(b, 0) : 4 + (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(b);
            while (p + 10 <= size && b[p] != 0)
            {
                string id = Encoding.ASCII.GetString(b, p, 4);
                int fsz = ver == 4 ? Syncsafe(b, p + 4) : (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p + 4));
                p += 10;
                if (fsz <= 0 || p + fsz > size) break;
                if (id is "TIT2" or "TPE1" or "TALB" or "TRCK")
                {
                    string v = Text(b, p, fsz);
                    switch (id)
                    {
                        case "TIT2": t.Title = v; break;
                        case "TPE1": t.Artist = v; break;
                        case "TALB": t.Album = v; break;
                        case "TRCK": t.Track = v; break;
                    }
                }
                p += fsz;
            }
        }
        catch { }
        return t;
    }

    static int Syncsafe(byte[] b, int o) => (b[o] & 0x7f) << 21 | (b[o + 1] & 0x7f) << 14 | (b[o + 2] & 0x7f) << 7 | (b[o + 3] & 0x7f);

    static string Text(byte[] b, int p, int len)
    {
        if (len < 1) return "";
        byte enc = b[p];
        var span = b.AsSpan(p + 1, len - 1);
        string s = enc switch
        {
            1 => Encoding.Unicode.GetString(span.Length >= 2 && span[0] == 0xFE && span[1] == 0xFF
                     ? Swap(span.ToArray()) : span.ToArray()).TrimStart('\uFEFF'),
            2 => Encoding.BigEndianUnicode.GetString(span),
            3 => Encoding.UTF8.GetString(span),
            _ => Encoding.Latin1.GetString(span)
        };
        int z = s.IndexOf('\0');
        return (z >= 0 ? s[..z] : s).Trim();
    }

    static byte[] Swap(byte[] a)
    {
        for (int i = 0; i + 1 < a.Length; i += 2) (a[i], a[i + 1]) = (a[i + 1], a[i]);
        return a;
    }
}

// Dosyadan kanal kanal (planar) ham DSD baytı okur. Bayt değerine dokunmaz; yalnız kanalları ayırır.
unsafe sealed class DsdReader : IDisposable
{
    const int BufSize = 1 << 20;
    static byte* s_buf;                 // tek üretici iş parçacığı kullanır; bir kez ayrılır

    readonly DsdTrack _t;
    readonly SafeFileHandle _fh;
    long _pos;                          // kanal başına bayt konumu

    public DsdReader(DsdTrack t, long startOffset)
    {
        if (s_buf == null) s_buf = (byte*)NativeMemory.Alloc(BufSize);
        if (t.Kind == DsdContainer.Dsf && (long)t.BlockSize * t.Channels > BufSize)
            throw new InvalidDataException("DSF block group too large");
        _t = t;
        _pos = Math.Clamp(startOffset, 0, t.BytesPerChannel);
        _fh = File.OpenHandle(t.Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
    }

    // dst[c] adresine en çok max bayt yazar; yazılan kanal başı bayt sayısını döner (0 = parça bitti).
    public int Read(byte** dst, int max)
    {
        long remain = _t.BytesPerChannel - _pos;
        if (remain <= 0 || max <= 0) return 0;
        int want = (int)Math.Min(max, remain);
        int nch = _t.Channels;

        if (_t.Kind == DsdContainer.Dsf)
        {
            int bs = _t.BlockSize;
            long blk = _pos / bs;
            int intra = (int)(_pos % bs);
            int n = Math.Min(want, bs - intra);
            int group = bs * nch;
            ReadAt(_t.DataOffset + blk * group, group);
            for (int c = 0; c < nch; c++)
                Buffer.MemoryCopy(s_buf + (long)c * bs + intra, dst[c], n, n);
            _pos += n;
            return n;
        }
        else
        {
            int frames = Math.Min(want, BufSize / nch);
            ReadAt(_t.DataOffset + _pos * nch, frames * nch);
            byte* s = s_buf;
            if (nch == 2)
            {
                byte* d0 = dst[0], d1 = dst[1];
                for (int i = 0; i < frames; i++) { d0[i] = s[0]; d1[i] = s[1]; s += 2; }
            }
            else
            {
                for (int i = 0; i < frames; i++)
                    for (int c = 0; c < nch; c++) dst[c][i] = *s++;
            }
            _pos += frames;
            return frames;
        }
    }

    void ReadAt(long offset, int count)
    {
        int done = 0;
        while (done < count)
        {
            int n = RandomAccess.Read(_fh, new Span<byte>(s_buf + done, count - done), offset + done);
            if (n <= 0) break;
            done += n;
        }
        if (done < count) new Span<byte>(s_buf + done, count - done).Clear();   // kesik dosya
    }

    public void Dispose() => _fh.Dispose();
}
