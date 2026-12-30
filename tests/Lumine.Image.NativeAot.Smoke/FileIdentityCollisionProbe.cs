using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Lumine.Core;
using Microsoft.Win32.SafeHandles;

internal static class FileIdentityCollisionProbe
{
    private static readonly (string Name, int Count, int Delay, bool Atomic, int Side)[] Cases =
        [("immediate-in-place", 128, 0, false, 64), ("separated-in-place", 32, 20, false, 64),
         ("atomic-replace", 64, 0, true, 64), ("20MB-in-place", 16, 0, false, 2640)];

    internal static async Task RunAsync(string root)
    {
        Directory.CreateDirectory(root);
        foreach (var (name, count, delay, atomic, side) in Cases)
        {
            var first = Bmp(side, 17);
            var second = Bmp(side, 213);
            var firstHash = Convert.ToHexString(SHA256.HashData(first));
            var secondHash = Convert.ToHexString(SHA256.HashData(second));
            if (firstHash == secondHash) throw new InvalidOperationException("Invalid fixture.");
            var fallbackCollisions = 0;
            var normalCollisions = 0;
            var sameChange = 0;
            var sameId = 0;
            var kinds = new Dictionary<FileSourceIdentityKind, int>();
            var stamps = new HashSet<long>();
            for (var trial = 0; trial < count; trial++)
            {
                var path = Path.Combine(root, $"source-{name}-{trial}.bmp");
                var replacement = path + ".new";
                await File.WriteAllBytesAsync(path, first).ConfigureAwait(false);
                var stamp = DateTime.UtcNow.AddMinutes(-5);
                File.SetLastWriteTimeUtc(path, stamp);
                if (atomic)
                {
                    await File.WriteAllBytesAsync(replacement, second).ConfigureAwait(false);
                    File.SetLastWriteTimeUtc(replacement, stamp);
                }
                var initial = new FileInfo(path);
                var original = Observe(path);
                if (original.Hash != firstHash) throw new InvalidOperationException("Initial bytes wrong.");
                if (delay > 0) await Task.Delay(delay).ConfigureAwait(false);
                if (atomic) File.Move(replacement, path, overwrite: true);
                else await File.WriteAllBytesAsync(path, second).ConfigureAwait(false);
                File.SetLastWriteTimeUtc(path, stamp);
                var current = new FileInfo(path);
                var changed = Observe(path);
                if (changed.Hash != secondHash || current.Length != initial.Length
                    || current.LastWriteTimeUtc.Ticks != initial.LastWriteTimeUtc.Ticks)
                    throw new InvalidOperationException("Same-stat mutation fixture changed.");
                var fallbackSame = original.Fallback == changed.Fallback;
                var normalSame = original.Normal == changed.Normal;
                var changeSame = original.Basic.ChangeTime == changed.Basic.ChangeTime;
                var idSame = original.FileId.Equals(changed.FileId);
                if (fallbackSame) fallbackCollisions++;
                if (normalSame) normalCollisions++;
                if (changeSame) sameChange++;
                if (idSame) sameId++;
                kinds.TryGetValue(changed.Kind, out var previous);
                kinds[changed.Kind] = previous + 1;
                stamps.Add(changed.Basic.ChangeTime - original.Basic.ChangeTime);
                if (fallbackSame || normalSame || trial < 3)
                    Console.WriteLine($"[identity-observation] scenario={name} trial={trial} fallbackSame={fallbackSame} normalSame={normalSame} kind={changed.Kind} sameChange={changeSame} sameFileId={idSame} changeDelta100ns={changed.Basic.ChangeTime-original.Basic.ChangeTime} writeSame={original.Basic.LastWriteTime==changed.Basic.LastWriteTime} contentDifferent=True");
                File.Delete(path);
            }
            var kindSummary = string.Join(",", kinds.OrderBy(static x => x.Key).Select(static x => $"{x.Key}:{x.Value}"));
            Console.WriteLine($"[identity-summary] scenario={name} trials={count} fallbackCollisions={fallbackCollisions} normalCollisions={normalCollisions} sameChange={sameChange} sameFileId={sameId} changeDeltas={stamps.Count} kinds={kindSummary}");
        }
    }

    private static Observation Observe(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var fallback = FileSourceIdentityProbe.ReadWindowsFileIdIdentity(stream)
            ?? throw new InvalidOperationException("File-id fallback unavailable.");
        var normal = FileSourceIdentityProbe.Read(stream);
        if (!GetBasic(stream.SafeFileHandle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>())
            || !GetId(stream.SafeFileHandle, 18, out var fileId, (uint)Marshal.SizeOf<IdInfo>()))
            throw new InvalidOperationException($"Native info query failed: {Marshal.GetLastWin32Error()}");
        var hash = Convert.ToHexString(SHA256.HashData(stream));
        return new Observation(fallback.Value, normal.Value, normal.Kind, basic, fileId, hash);
    }

    private static byte[] Bmp(int side, byte changed)
    {
        var stride = checked((side * 3 + 3) & ~3);
        var bytes = new byte[checked(54 + stride * side)];
        bytes[0]=(byte)'B'; bytes[1]=(byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2,4), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10,4),54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14,4),40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18,4),side);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22,4),side);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26,2),1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28,2),24);
        bytes[54 + stride * (side / 2) + side / 2 * 3] = changed;
        return bytes;
    }

    private readonly record struct Observation(string Fallback, string Normal, FileSourceIdentityKind Kind, BasicInfo Basic, IdInfo FileId, string Hash);
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint FileAttributes;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IdInfo
    {
        public ulong VolumeSerialNumber, FileIdLow, FileIdHigh;
    }
    [DllImport("kernel32.dll", EntryPoint="GetFileInformationByHandleEx", SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasic(SafeFileHandle handle, int kind, out BasicInfo result, uint size);
    [DllImport("kernel32.dll", EntryPoint="GetFileInformationByHandleEx", SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetId(SafeFileHandle handle, int kind, out IdInfo result, uint size);
}
