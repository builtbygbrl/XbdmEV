using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Dict = System.Collections.Generic.Dictionary<string,object>;

internal sealed partial class DownloadClient
{
    static string Item(string path)
    {
        path=path.Replace('/','\\');
        PathArgument(path);
        var parts=path.Split('\\');
        if (parts.Length<2 || parts.Skip(1).Any(s=>s.Length==0 || s.EndsWith(".") || s.EndsWith(" "))) throw new ArgumentException("Select an item below the drive root.");
        return path;
    }
    internal Dict OpenText(string path)
    {
        Item(path);
        long size=Size(path);
        if (size>1048576) throw new InvalidDataException("The text editor supports files up to 1 MiB.");
        using (var output=new MemoryStream()) {
            ReadInto(path,size,output);
            var data=output.ToArray();
            if (data.Contains((byte)0)) throw new InvalidDataException("The file contains binary data.");
            bool bom=data.Take(3).SequenceEqual(new byte[]{239,187,191});
            int start=bom?3:0;
            using (var sha=SHA256.Create()) return new Dict {
                {"revision",BitConverter.ToString(sha.ComputeHash(data)).Replace("-","").ToLowerInvariant()},
                {"bom",bom},{"text",new UTF8Encoding(false,true).GetString(data,start,data.Length-start)}
            };
        }
    }
    void ReadInto(string path,long length,Stream output)
    {
        var buf=new byte[32768];
        for (long pos=0;pos<length;) {
            int n=(int)Math.Min(buf.Length,length-pos);
            Chunk(path,pos,buf,n); output.Write(buf,0,n); pos+=n;
        }
    }
    string Change(string command)
    {
        string verb=command.Split(' ')[0];
        bool active=new[]{"setmem","setcontext","debugger","break","stop","go","suspend","resume","halt","continue","stopon","nostopon"}.Contains(verb) || command.StartsWith("magicboot title=");
        return Request(command,status=>{ Expect(status,200); return status.Substring(4).Trim(); },false,active);
    }
    string Attrs(string path)
    {
        try { return string.Join(" ",Rows("getfileattributes"+PathArgument(path))); }
        catch (InvalidDataException e) { if (e.Message.StartsWith("XBDM replied 402")) return null; throw; }
    }
    static bool Flag(string fields,string flag)
    {
        return Regex.IsMatch(fields??"", @"(?:^|\s)"+flag+@"(?:\s|$)",RegexOptions.IgnoreCase);
    }
    void SendBytes(string command,Stream source)
    {
        long size=source.Length;
        if (size>uint.MaxValue) throw new IOException("Choose a file smaller than 4 GiB.");
        Request(command+" length=0x"+size.ToString("x"),status=>{
            if (size==0 && status.StartsWith("200")) return true;
            Expect(status,204);
            source.Position=0;
            var data=new byte[65536];
            long sent=0;
            for (int n;(n=source.Read(data,0,data.Length))!=0;) {
                cancel.ThrowIfCancellationRequested();
                sent+=n; if (sent>size) throw new IOException("Source grew during transfer.");
                socket.GetStream().Write(data,0,n);
            }
            if (sent!=size) throw new IOException("Source shrank during transfer.");
            Expect(Line(),200); return true;
        },false);
    }
    string MoveItem(string from,string to)
    {
        return Change("rename"+PathArgument(Item(from))+" newname=\""+Item(to)+"\"");
    }
    void VerifyUpload(string path,Stream source)
    {
        if (Size(path)!=source.Length) throw new InvalidDataException("Uploaded length differs.");
        using (var sha=SHA256.Create())
        using (var remote=SHA256.Create()) {
            source.Position=0;
            byte[] expected=sha.ComputeHash(source);
            using (var hashStream=new CryptoStream(Stream.Null,remote,CryptoStreamMode.Write)) {
                ReadInto(path,source.Length,hashStream); hashStream.FlushFinalBlock();
                if (!expected.SequenceEqual(remote.Hash)) throw new InvalidDataException("Uploaded file failed SHA-256 verification.");
            }
        }
    }
    string ReplaceFile(string path,Stream data,Action check)
    {
        path=Item(path);
        string original=Attrs(path);
        if (Flag(original,"directory") || Flag(original,"readonly")) throw new IOException("Choose a writable file.");
        string prefix=path.Substring(0,path.LastIndexOf('\\')+1)+"ev-"+Guid.NewGuid().ToString("N");
        string stage=prefix+".tmp", backup=prefix+".bak";
        try {
            SendBytes("sendfile"+PathArgument(stage),data);
            VerifyUpload(stage,data);
            if (original!=null) {
                var flags=new List<string>();
                if (Flag(original,"hidden")) flags.Add("hidden=1");
                foreach (Match m in Regex.Matches(original,@"(?:^|\s)(createhi|createlo)=(0x[\da-f]+|\d+)(?=\s|$)",RegexOptions.IgnoreCase))
                    flags.Add(m.Groups[1].Value+"="+m.Groups[2].Value);
                if (flags.Count>0) Change("setfileattributes"+PathArgument(stage)+" "+string.Join(" ",flags));
            }
            if (check!=null) check();
            cancel.ThrowIfCancellationRequested();
        } catch (Exception e) {
            var prior=cancel;
            using (var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(12))) {
                SetCancellation(cleanup.Token);
                try { if (Attrs(stage)!=null) Change("delete"+PathArgument(stage)); }
                catch (Exception cleanupError) { throw new IOException(e.Message+" Inspect "+stage+". "+cleanupError.Message,e); }
                finally { SetCancellation(prior); }
            }
            throw;
        }
        var previous=cancel;
        using (var commit=new CancellationTokenSource(TimeSpan.FromSeconds(15))) {
            SetCancellation(commit.Token);
            try {
                if (original!=null) MoveItem(path,backup);
                try { MoveItem(stage,path); }
                catch {
                    if (original!=null && Attrs(path)==null) MoveItem(backup,path);
                    throw;
                }
                if (original!=null) Change("delete"+PathArgument(backup));
            } catch (Exception e) { throw new IOException(e.Message+" Inspect "+path+", "+stage+" and "+backup+" before retrying.",e); }
            finally { SetCancellation(previous); }
        }
        return "Verified and saved "+path;
    }
    string SaveText(Dict args)
    {
        string path=Item((string)args["path"]), text=(string)args["text"];
        string revision=args.ContainsKey("revision")?(string)args["revision"]:null;
        Dict old=null;
        Action check=()=>{
            if (revision==null) { if (Attrs(path)!=null) throw new IOException("Open the existing file before saving."); }
            else { old=OpenText(path); if ((string)old["revision"]!=revision) throw new IOException("The file changed. Reopen it before saving."); }
        };
        check();
        if (old!=null) {
            var prior=(string)old["text"];
            if (prior.Contains("\n") && !prior.Contains("\r")) text=text.Replace("\r\n","\n");
            if ((bool)old["bom"]) text="\ufeff"+text;
        }
        var bytes=new UTF8Encoding(false,true).GetBytes(text);
        if (bytes.Length>1048576 || text.Contains('\0')) throw new ArgumentException("Enter UTF-8 text up to 1 MiB without null bytes.");
        using (var content=new MemoryStream(bytes)) return ReplaceFile(path,content,check);
    }
    string Upload(string path,string source)
    {
        using (var data=File.OpenRead(source)) return ReplaceFile(path,data,null);
    }
    string Rewrite(string name,string path,Dict args)
    {
        string original=Attrs(path);
        if (original==null || Flag(original,"directory")) throw new IOException("Choose an existing file.");
        bool resize=name=="resize";
        string verb=resize?"fileeof":"writefile";
        List<string> verbs;
        try { verbs=Rows("help"); } catch (InvalidDataException) { verbs=new List<string>(); }
        long size=resize?Number(args,"size",0,0,uint.MaxValue):0;
        long offset=resize?0:Number(args,"offset",0,0,uint.MaxValue);
        using (var data=resize?null:File.OpenRead((string)args["source"])) {
            if (!resize && offset+data.Length>uint.MaxValue) throw new ArgumentException("Range exceeds the 32-bit file limit.");
            if (!verbs.Contains("getfile",StringComparer.OrdinalIgnoreCase) || verbs.Contains(verb,StringComparer.OrdinalIgnoreCase)) {
                if (resize) return Change(verb+PathArgument(path)+" size="+size);
                SendBytes(verb+PathArgument(path)+" offset="+offset,data); return "Wrote byte range.";
            }
            string scratch=Path.Combine(Path.GetTempPath(),"XbdmEV-"+Guid.NewGuid().ToString("N")+".tmp");
            using (var staged=new FileStream(scratch,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,FileOptions.DeleteOnClose)) {
                long oldSize=Size(path);
                ReadInto(path,resize?Math.Min(oldSize,size):oldSize,staged);
                if (resize) staged.SetLength(size);
                else if (data.Length!=0) { staged.Position=offset; data.CopyTo(staged); }
                return ReplaceFile(path,staged,()=>{ if (Attrs(path)!=original) throw new IOException("File attributes changed."); });
            }
        }
    }
}
