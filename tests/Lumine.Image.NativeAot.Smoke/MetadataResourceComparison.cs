using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Lumine.Image;

namespace Lumine.Image.MetadataExperiment;

// Diagnostic only, independently launched on the exact PR commit.
// Counts process-wide OS read transfers, NOT physical storage bytes or exclusively parser reads.
internal static class MetadataResourceComparison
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

    internal static void Run(string[] args)
    {
        if(args.Length<2)throw new ArgumentException("Expected diagnostics mode.");
        string mode=args[1];
        if(mode=="golden" && args.Length==2)
        {
            string root=Path.Combine(Path.GetTempPath(),"lumine-metadata-golden-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                PngMetadataComparison.Run(root);
                ComfyGraphComparison.Run();
                FlatMetadataComparison.Run();
                ExifContainerComparison.Run();
                EncodedMetadataComparison.Run();
                UnifiedMetadataComparison.Run();
                OfficialComfyWorkflowComparison.Run();
                PublishedFlatMetadataComparison.Run();
                MetadataSourceComparison.Run(root);
                Console.WriteLine("[metadata-818-diagnostics] independent golden passed");
            }
            finally
            {
                GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
                VipsRuntimePolicy.ShutdownProcessLifetime();
                Directory.Delete(root,true);
            }
            return;
        }
        if(args.Length!=3)throw new ArgumentException("Expected diagnostics mode and corpus directory.");
        string directory=Path.GetFullPath(args[2]);
        if(mode=="prepare")
        {
            PngMetadataComparison.CreateResourceCorpus(directory);
            Console.WriteLine("[metadata-818-resource] prepared 1000 synthetic PNG files, 40 large");
            return;
        }
        if(mode is not ("managed" or "netvips"))throw new ArgumentException("Unknown diagnostics mode.");
        var files=Directory.GetFiles(directory,"*.png").OrderBy(x=>x,StringComparer.Ordinal).ToArray();
        if(files.Length!=1000)throw new InvalidDataException("Expected 1000 corpus files.");
        var expected=new[]{("prompt",PngMetadataComparison.ResourcePrompt),("workflow",PngMetadataComparison.ResourceWorkflow)};
        long totalFileBytes=files.Sum(x=>new FileInfo(x).Length);
        var times=new double[files.Length];
        using var process=Process.GetCurrentProcess();
        // One warm-up, then independent full-process run. OS cache state is not controlled.
        if(mode=="managed"){using var f=File.OpenRead(files[0]);_=BoundedPngTextReader.Read(f);}
        else _=PngMetadataComparison.NativeText(files[0]);
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        process.Refresh();
        long baselineWorkingSet=process.WorkingSet64,baselinePrivate=process.PrivateMemorySize64;
        long sampledPeakWorkingSet=baselineWorkingSet,sampledPeakPrivate=baselinePrivate;
        long beforeAlloc=GC.GetTotalAllocatedBytes(precise:true);
        TimeSpan beforeCpu=process.TotalProcessorTime;
        var beforeIo=Io(process);
        long streamBytes=0,exact=0,complete=0;
        var wall=Stopwatch.StartNew();
        try
        {
            for(int i=0;i<files.Length;i++)
            {
                long start=Stopwatch.GetTimestamp();
                List<(string Key,string Text)> found;
                if(mode=="managed")
                {
                    using var file=File.OpenRead(files[i]);
                    var read=BoundedPngTextReader.Read(file);
                    streamBytes+=read.BytesRead;
                    found=read.Entries.Select(e=>(e.Keyword,e.Text)).ToList();
                }
                else found=PngMetadataComparison.NativeText(files[i]);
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
            string logical=mode=="managed"?streamBytes.ToString(CultureInfo.InvariantCulture):"unavailable";
            Console.WriteLine(FormattableString.Invariant(
                $"[metadata-818-resource] mode={mode} files={files.Length} source_bytes={totalFileBytes} exact={exact}/2000 complete={complete}/1000 wall_ms={wall.Elapsed.TotalMilliseconds:F3} cpu_ms={cpu:F3} p50_ms={(times[499]+times[500])/2:F5} p95_ms={times[949]:F5} max_ms={times[^1]:F5} managed_alloc_bytes={allocated} baseline_ws={baselineWorkingSet} sampled_peak_ws={sampledPeakWorkingSet} lifetime_peak_ws={lifetimePeak} baseline_private={baselinePrivate} sampled_peak_private={sampledPeakPrivate} end_ws={process.WorkingSet64} end_private={process.PrivateMemorySize64} os_read_transfer_bytes={osRead} os_read_ops={osOps} parser_stream_bytes={logical}"));
            if(mode=="managed" && (exact!=2000 || complete!=1000))
                throw new InvalidDataException("Managed resource corpus accuracy regression.");
        }
        finally
        {
            GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
            if(mode=="netvips")VipsRuntimePolicy.ShutdownProcessLifetime();
        }
    }
}
