using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DSDPlayer;

static class Program
{
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int StrCmpLogicalW(string a, string b);
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

    [STAThread]
    static int Main(string[] args)
    {
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; } catch { }

        // Tanı araçları (ayar değil): konsoldan çalıştırılır.
        if (args.Length > 0 && args[0].StartsWith("--"))
        {
            if (!Console.IsOutputRedirected) AttachConsole(-1);
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            switch (args[0])
            {
                case "--probe": return Tools.Probe();
                case "--dump": return Tools.Dump(args);
                case "--info": return Tools.Info(args);
                case "--keytest": return Tools.KeyTest(args);
            }
        }

        // Tek örnek: program açıksa dosyalar açık pencereye gönderilir (DAC'ı ikinci bir örnek tutamaz).
        using var mutex = new Mutex(true, @"Local\DSDPlayer_r1", out bool first);
        if (!first)
        {
            Forward(args);
            return 0;
        }

        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm(args));
        return 0;
    }

    static void Forward(string[] args)
    {
        try
        {
            AllowSetForegroundWindow(-1);
            using var c = new NamedPipeClientStream(".", MainForm.PipeName, PipeDirection.Out);
            c.Connect(3000);
            using var w = new StreamWriter(c, new UTF8Encoding(false));
            foreach (var a in args) w.WriteLine(Path.GetFullPath(a.Trim('"')));
        }
        catch { }
    }

    public static List<string> Collect(List<string> paths)
    {
        var result = new List<string>();
        var loose = new List<string>();
        foreach (var raw in paths)
        {
            string p = raw.Trim('"');
            if (Directory.Exists(p))
            {
                var files = Directory.EnumerateFiles(p, "*.*", SearchOption.AllDirectories)
                                     .Where(DsdTrack.IsDsdFile).ToList();
                files.Sort(StrCmpLogicalW);
                result.AddRange(files);
            }
            else if (File.Exists(p) && DsdTrack.IsDsdFile(p)) loose.Add(Path.GetFullPath(p));
        }
        loose.Sort(StrCmpLogicalW);
        result.InsertRange(0, loose);
        return result;
    }
}
