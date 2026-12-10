using System.Security.Cryptography;
using System.Text.Json;

namespace Lumine.App;

// This optical fixture is deliberately frozen. Changing any artwork, oracle
// label, or split requires reviewing provenance and explicitly updating the pin.
internal static class SimilarityPilotInput
{
    internal const string RootFlag="--similarity-pilot=";
    internal const string Version="843-cc0-pilot-v2";
    internal const string OracleSha256="1aad99a21cf242fa116fe44eed1188dbc22236fa6e8949afb0336602feb6a69c";
    internal const int MaxImageBytes=6_000_000;
    internal sealed record Image(string Name,string Sha256);
    internal sealed record Policy(int? NearD,int? NearP,int? NearQ,int? GeometryP,int? GeometryQ,int Limit);
    internal sealed record Fixture(string Split,string PolicySha256,Policy Radii,
        Dictionary<string,Image> Images,Dictionary<string,List<string>> Queries);

    internal static string? Optional(IReadOnlyList<string> args,string flag)
    {
        string? found=null;
        foreach(string arg in args)
        {
            if(!arg.StartsWith(flag,StringComparison.Ordinal))continue;
            if(found is not null||arg.Length==flag.Length)
                throw new ArgumentException("Missing or duplicate pilot argument "+flag,nameof(args));
            found=arg[flag.Length..];
        }
        return found;
    }

    internal static string Required(IReadOnlyList<string> args,string flag)=>
        Optional(args,flag)??throw new ArgumentException("Missing pilot argument "+flag,nameof(args));

    internal static void RequireLocalPath(string path)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("The product pilot requires Windows.");
        if(path.StartsWith(@"\\",StringComparison.Ordinal)||Path.GetPathRoot(path) is not {Length:3} root||
            new DriveInfo(root).DriveType!=DriveType.Fixed)
            throw new ArgumentException("Pilot paths must be on a local fixed drive.",nameof(path));
        for(string? p=path;p is not null;p=Path.GetDirectoryName(p))
        {
            if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)
                throw new ArgumentException("Pilot paths may not use reparse points.",nameof(path));
        }
    }

    internal static bool InsideOrEqual(string parent,string path)
    {
        var relative=Path.GetRelativePath(parent,path);
        return !Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,
            StringComparison.Ordinal);
    }

    internal static string ResolveFreshData(IReadOnlyList<string> args)
    {
        string output=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Required(args,"--data-dir=")));
        string fixture=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Required(args,RootFlag)));
        RequireLocalPath(Path.GetDirectoryName(output)??throw new ArgumentException("Specify a new, non-root data directory.",nameof(args)));
        RequireLocalPath(fixture);
        if(InsideOrEqual(fixture,output)||InsideOrEqual(output,fixture))
            throw new ArgumentException("Pilot requires a new data directory outside and separate from the fixture.",nameof(args));
        try
        {
            // An existing file, directory or reparse point is never a clean output.
            _=File.GetAttributes(output);
            throw new ArgumentException("Pilot data directory already exists.",nameof(args));
        }
        catch(FileNotFoundException){return output;}
        catch(DirectoryNotFoundException){return output;}
    }

    internal static byte[] ReadBounded(string path,int max)
    {
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length<1||input.Length>max)throw new InvalidDataException("Pilot input is outside the file size budget.");
        byte[] data=new byte[checked((int)input.Length)];
        input.ReadExactly(data);
        if(input.ReadByte()!=-1)throw new InvalidDataException("Pilot input size changed.");
        return data;
    }

    internal static string Digest(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static Fixture Parse(byte[] oracle,byte[] policy,string split)
    {
        if(split is not ("calibration" or "holdout"))throw new ArgumentOutOfRangeException(nameof(split));
        if(Digest(oracle)!=OracleSha256)throw new InvalidDataException("Unexpected pilot oracle SHA-256.");
        using var manifest=JsonDocument.Parse(oracle);
        using var policies=JsonDocument.Parse(policy);
        var root=manifest.RootElement;
        if(root.GetProperty("version").GetString()!=Version)throw new InvalidDataException("Unexpected pilot version.");
        var radii=ParsePolicy(policies.RootElement);
        var images=new Dictionary<string,Image>(StringComparer.Ordinal);
        foreach(var item in root.GetProperty("images").EnumerateObject())
        {
            if(item.Value.GetProperty("split").GetString()!=split)continue;
            string id=item.Name,path=item.Value.GetProperty("path").GetString()!;
            if(id.Length is <1 or >64||id.Any(c=>c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-'))||
                (path!=split+"/"+id+".png"&&path!=split+"/"+id+".jpg"))
                throw new InvalidDataException("Pilot rejected an unexpected image path.");
            images.Add(id,new(Path.GetFileName(path),item.Value.GetProperty("sha256").GetString()!));
        }
        var queries=new Dictionary<string,List<string>>(StringComparer.Ordinal);
        foreach(var pair in root.GetProperty("pairs").EnumerateArray())
        {
            string query=pair.GetProperty("query").GetString()!,candidate=pair.GetProperty("candidate").GetString()!;
            if(!images.ContainsKey(query))continue;
            if(query==candidate||!images.ContainsKey(candidate))throw new InvalidDataException("Invalid pilot split pair.");
            if(!queries.TryGetValue(query,out var targets))queries.Add(query,targets=[]);
            if(targets.Contains(candidate,StringComparer.Ordinal))throw new InvalidDataException("Duplicate pilot pair.");
            targets.Add(candidate);
        }
        if(images.Count!=(split=="calibration"?64:48)||queries.Count!=(split=="calibration"?8:6))
            throw new InvalidDataException("Incomplete pilot split.");
        return new(split,Digest(policy),radii,images,queries);
    }

    internal static void VerifyCalibration(Fixture holdout,byte[] calibration,string exeSha256)
    {
        using var doc=JsonDocument.Parse(calibration);
        var p=doc.RootElement;
        if(holdout.Split!="holdout"||p.GetProperty("split").GetString()!="calibration"||
            p.GetProperty("fixture_version").GetString()!=Version||
            p.GetProperty("fixture_sha256").GetString()!=OracleSha256||
            p.GetProperty("policy_sha256").GetString()!=holdout.PolicySha256||
            p.GetProperty("program_sha256").GetString()!=exeSha256||
            p.GetProperty("descriptor_version").GetInt32()!=Lumine.Library.SimilarityDescriptorContract.Version)
            throw new InvalidDataException("Holdout requires a calibration report for this fixture, executable, descriptor and exact policy bytes.");
    }

    private static Policy ParsePolicy(JsonElement root)
    {
        string[] expected=["near_d64","near_p63","near_p255","geometry_p63","geometry_p255","limit"];
        var values=new Dictionary<string,int?>(StringComparer.Ordinal);
        foreach(var field in root.EnumerateObject())
        {
            if(!expected.Contains(field.Name,StringComparer.Ordinal)||!values.TryAdd(field.Name,
                field.Value.ValueKind==JsonValueKind.Null?null:field.Value.GetInt32()))
                throw new InvalidDataException("Unknown or duplicate pilot policy field.");
        }
        if(values.Count!=expected.Length)throw new InvalidDataException("Incomplete pilot policy.");
        int? Radius(string key,int max)
        {
            var v=values[key];
            if(v<0||v>max)throw new InvalidDataException("Pilot radius out of range.");
            return v;
        }
        var p=new Policy(Radius("near_d64",64),Radius("near_p63",63),Radius("near_p255",255),
            Radius("geometry_p63",63),Radius("geometry_p255",255),values["limit"]??0);
        if(p.Limit is <1 or >64||p is {NearD:null,NearP:null,NearQ:null}||p is {GeometryP:null,GeometryQ:null})
            throw new InvalidDataException("Pilot requires active radii and a limit from 1 to 64.");
        return p;
    }
}
