using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using MetadataExtractor.Formats.Png;

namespace Lumine.MetadataExtractorDiagnostic;

// Benchmark only. Never invoke on user-provided or malformed library files.
// It uses the same fixed synthetic PNG corpus and comparable process metrics as #818.
internal static class Program
{
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount,WriteOperationCount,OtherOperationCount;
        public ulong ReadTransferCount,WriteTransferCount,OtherTransferCount;
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process,out IoCounters counters);

    private static IoCounters? Io(Process p)
    {
        if(!OperatingSystem.IsWindows())return null;
        return GetProcessIoCounters(p.Handle,out var c)?c:null;
    }


    private static List<(string Key,string Text)> ReadText(string path)
    {
        using var stream=File.OpenRead(path);
        var result=new List<(string Key,string Text)>();
        foreach(var directory in PngMetadataReader.ReadMetadata(stream))
        {
            if(directory.HasError)throw new InvalidDataException(string.Join("; ",directory.Errors));
            if(directory is PngDirectory png &&
                png.GetObject(PngDirectory.TagTextualData) is IEnumerable<MetadataExtractor.KeyValuePair> pairs)
                foreach(var pair in pairs)result.Add((pair.Key,pair.Value.ToString()));
        }
        return result;
    }

    private static void Main(string[] args)
    {
        if(args.Length!=1)throw new ArgumentException("Expected controlled synthetic corpus directory.");
        string directory=Path.GetFullPath(args[0]);
        var files=Directory.GetFiles(directory,"*.png").OrderBy(x=>x,StringComparer.Ordinal).ToArray();
        if(files.Length!=1000)throw new InvalidDataException("Expected 1000 corpus files.");
        var expected=new[]{("prompt","{\"3\":{\"class_type\":\"KSampler\",\"inputs\":{\"seed\":42}}}"),("workflow","{\"nodes\":[]}")};
        long totalFileBytes=files.Sum(x=>new FileInfo(x).Length);
        // Controlled synthetic CI corpus only; size checks are not a security sandbox.
        if(totalFileBytes!=126253280 || files.Any(x=>new FileInfo(x).Length>4*1024*1024))
            throw new InvalidDataException("Expected exact diagnostic corpus size.");
        var times=new double[files.Length];
        using var process=Process.GetCurrentProcess();
        // One warm-up, then independent full-process run. OS cache state is not controlled.
        _=ReadText(files[0]);
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        process.Refresh();
        long baselineWorkingSet=process.WorkingSet64,baselinePrivate=process.PrivateMemorySize64;
        long sampledPeakWorkingSet=baselineWorkingSet,sampledPeakPrivate=baselinePrivate;
        long beforeAlloc=GC.GetTotalAllocatedBytes(precise:true);
        TimeSpan beforeCpu=process.TotalProcessorTime;
        var beforeIo=Io(process);
        long exact=0,complete=0;
        var wall=Stopwatch.StartNew();
        try
        {
            for(int i=0;i<files.Length;i++)
            {
                long start=Stopwatch.GetTimestamp();
                var found=ReadText(files[i]);
                times[i]=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                int matches=0;
                foreach(var e in expected)if(found.Remove(e))matches++;
                exact+=matches;
                if(matches==expected.Length && found.Count==0)complete++;
                if((i%25)==0 || i==files.Length-1)
                {
                    process.Refresh();
                    sampledPeakWorkingSet=Math.Max(sampledPeakWorkingSet,process.WorkingSet64);
                    sampledPeakPrivate=Math.Max(sampledPeakPrivate,process.PrivateMemorySize64);
                }
            }
            wall.Stop();
            process.Refresh();
            var afterIo=Io(process);
            double cpu=(process.TotalProcessorTime-beforeCpu).TotalMilliseconds;
            long allocated=GC.GetTotalAllocatedBytes(precise:true)-beforeAlloc;
            long lifetimePeak=process.PeakWorkingSet64;
            Array.Sort(times);
            string osRead=beforeIo is { } a && afterIo is { } b && b.ReadTransferCount>=a.ReadTransferCount
                ?(b.ReadTransferCount-a.ReadTransferCount).ToString(CultureInfo.InvariantCulture):"unavailable";
            string osOps=beforeIo is { } c && afterIo is { } d && d.ReadOperationCount>=c.ReadOperationCount
                ?(d.ReadOperationCount-c.ReadOperationCount).ToString(CultureInfo.InvariantCulture):"unavailable";
            const string logical="unavailable";
            Console.WriteLine(FormattableString.Invariant(
                $"[metadata-818-resource] mode=metadataextractor files={files.Length} source_bytes={totalFileBytes} exact={exact}/2000 complete={complete}/1000 wall_ms={wall.Elapsed.TotalMilliseconds:F3} cpu_ms={cpu:F3} p50_ms={(times[499]+times[500])/2:F5} p95_ms={times[949]:F5} max_ms={times[^1]:F5} managed_alloc_bytes={allocated} baseline_ws={baselineWorkingSet} sampled_peak_ws={sampledPeakWorkingSet} lifetime_peak_ws={lifetimePeak} baseline_private={baselinePrivate} sampled_peak_private={sampledPeakPrivate} end_ws={process.WorkingSet64} end_private={process.PrivateMemorySize64} os_read_transfer_bytes={osRead} os_read_ops={osOps} parser_stream_bytes={logical}"));
            // Accuracy is measured, not assumed; candidate rejection is documented separately.
        }
        finally
        {
            GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        }
    }
}
