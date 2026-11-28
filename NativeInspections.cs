using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dict = System.Collections.Generic.Dictionary<string,object>;

internal sealed partial class DownloadClient
{
    static readonly Dictionary<string,string> simple = new Dictionary<string,string> {
        {"system_info","systeminfo"},{"list_drives","drivelist"},{"monitor_help","help"},{"console_name","dbgname"},
        {"console_type","consoletype"},{"monitor_version","dmversion"},{"console_features","consolefeatures"},
        {"console_time","systime"},{"title_address","altaddr"},{"network_addresses","getnetaddrs"},
        {"socket_info","getsockinfo"},{"running_title","xbeinfo running"},{"process_id","getpid"},
        {"thread_ids","threads"},{"console_memory","consolemem"},{"debug_memory_size","debugmemsize"},
        {"dump_mode","dumpmode"},{"dump_settings","dumpsettings"},{"performance_counters","pclist"}
    };
    static long Number(Dict args,string key,long fallback,long min,long max)
    {
        object val; long n;
        if (!args.TryGetValue(key,out val)) return fallback;
        if (!long.TryParse(Convert.ToString(val,CultureInfo.InvariantCulture),out n) || n < min || n > max) throw new ArgumentException("Invalid " + key + ".");
        return n;
    }
    static string QuotedName(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 255 || value.Any(c => c < 32 || c > 126 || c == '"')) throw new ArgumentException("Invalid name.");
        return " name=\"" + value + "\"";
    }
    static Dict Fields(IEnumerable<string> lines, params string[] keys)
    {
        var result = new Dict(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
            foreach (Match match in Regex.Matches(line,@"(?:^|\s)(\w+)=(?:""([^""]*)""|(\S+))")) {
                string key=match.Groups[1].Value.ToLowerInvariant();
                if (keys.Contains(key)) result[key]=match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
            }
        if (result.Count == 0) throw new InvalidDataException("No recognized fields in monitor reply.");
        return result;
    }
    internal object Inspect(string name,Dict args)
    {
        string command;
        if (simple.TryGetValue(name,out command)) return Rows(command).ToArray();
        switch (name) {
        case "memory": return MemoryView(ArgWord(args,"address"),(int)Number(args,"length",256,1,65536));
        case "memory_search": return SearchMemory(ArgWord(args,"address"),(int)Number(args,"length",4096,1,16777216),DebugBytes((string)args["pattern"]));
        case "memory_regions": return Rows("walkmem").ToArray();
        case "thread_context": return Rows("getcontext thread=0x"+ArgWord(args,"thread").ToString("x8")+" control int fp").ToArray();
        case "debugger_status": return Rows("isdebugger").ToArray();
        case "thread_stop": return Rows("isstopped thread=0x"+ArgWord(args,"thread").ToString("x8")).ToArray();
        case "status":
            CheckConnection();
            if (socket == null) {
                try { Open(); } catch { Dispose(); cancel.ThrowIfCancellationRequested(); throw; }
            }
            return new Dict { {"host",host.ToString()},{"port",port},{"greeting",greeting} };
        case "file_info": return Rows("getfileattributes"+PathArgument((string)args["path"])).ToArray();
        case "drive_space": return Rows("drivefreespace"+PathArgument((string)args["path"])).ToArray();
        case "executable_info": return Rows("xbeinfo"+PathArgument((string)args["path"])).ToArray();
        case "list_directory":
            var rows = Rows("dirlist"+PathArgument((string)args["path"]));
            long offset = Number(args,"offset",0,0,int.MaxValue);
            return new Dict { {"entries",rows.Skip((int)offset).Take(100).ToArray()},{"total",rows.Count},{"nextOffset",offset+100<rows.Count?(object)(offset+100):null} };
        case "read_file":
            string path=(string)args["path"], encoding=args.ContainsKey("encoding")?(string)args["encoding"]:"base64";
            if (encoding!="base64" && encoding!="utf8") throw new ArgumentException("Unknown encoding.");
            long size=Size(path), pos=Number(args,"offset",0,0,uint.MaxValue);
            if (pos>size) throw new ArgumentException("Offset is past the end of the file.");
            var bytes=new byte[(int)Math.Min(size-pos,Number(args,"length",4096,1,32768))];
            if (bytes.Length>0) Chunk(path,pos,bytes,bytes.Length);
            return new Dict { {"size",size},{"offset",pos},{"bytesRead",bytes.Length},{"nextOffset",pos+bytes.Length<size?(object)(pos+bytes.Length):null},
                {"encoding",encoding},{"data",encoding=="base64"?Convert.ToBase64String(bytes):Encoding.UTF8.GetString(bytes)} };
        case "loaded_modules": return Rows("modules").Select(row=>Convert.ToString(Fields(new[]{row},"name")["name"])).ToArray();
        case "module_sections":
            string module=(string)args["module"];
            if (module.Contains("/") || module.Contains("\\")) throw new ArgumentException("Enter a module name.");
            return Rows("modsections"+QuotedName(module)).Select(row=>Fields(new[]{row},"name","size","index")).ToArray();
        case "thread_activity":
            uint thread=unchecked((uint)Number(args,"id",0,int.MinValue,uint.MaxValue));
            return Fields(Rows("threadinfo thread=0x"+thread.ToString("x")),"name","priority","suspend","processor","createhi","createlo","currentprocessor","lastexception");
        case "read_counter":
            return Rows("querypc"+QuotedName((string)args["name"])+" type=0x"+Number(args,"type",0,0,uint.MaxValue).ToString("x")).ToArray();
        case "screenshot": return Capture(args.ContainsKey("layout")?(string)args["layout"]:"tiled");
        default: throw new ArgumentException("Unknown inspection.");
        }
    }
    static long TileOffset(int x,int y,int pitchPixels)
    {
        long tile=((x/32)+(long)(y/32)*((pitchPixels+31)/32))*512;
        int micro=((x&7)+(y&6)*4)*4;
        long offset=tile+(micro&~15)*2+(micro&15)+(y&8)*32+(y&1)*16;
        int bank=(((y&8)/4+x/8)&3)*64;
        return (offset&~511L)*8+(y&16)*128+(offset&448)*4+bank+(offset&63);
    }
    Dict Capture(string layout)
    {
        if (layout!="tiled" && layout!="linear") throw new ArgumentException("Unknown screenshot layout.");
        return Request("screenshot",status => {
            Expect(status,203);
            string header=Line().Replace(',',' ');
            uint format=SizeWord(header,"format",true)&0x7fffffff;
            if (format!=0x18280186 && format!=0x182801b6) throw new InvalidDataException("Unsupported framebuffer format.");
            int w=checked((int)SizeWord(header,"width",true)), h=checked((int)SizeWord(header,"height",true));
            int pitch=checked((int)SizeWord(header,"pitch",true)), length=checked((int)SizeWord(header,"framebuffersize",true));
            int ox=checked((int)SizeWord(header,"offsetx",false)), oy=checked((int)SizeWord(header,"offsety",false));
            if (w==0 || h==0 || length>16777216 || (long)w*h>4194304 || pitch%4!=0 || ((long)ox+w)*4>pitch || ((long)oy+h)*pitch>length)
                throw new InvalidDataException("Invalid framebuffer dimensions.");
            var frame=new byte[length]; Exact(frame,length);
            var pixels=new byte[w*h*3];
            for (int y=0;y<h;y++) {
                cancel.ThrowIfCancellationRequested();
                for (int x=0;x<w;x++) {
                    long i=layout=="linear"?(long)(oy+y)*pitch+(ox+x)*4:TileOffset(x+ox,y+oy,pitch/4);
                    if (i+4>length) throw new InvalidDataException("Tile exceeds the framebuffer.");
                    int p=(y*w+x)*3;
                    pixels[p]=frame[i]; pixels[p+1]=frame[i+1]; pixels[p+2]=frame[i+2];
                }
            }
            var bitmap=BitmapSource.Create(w,h,96,96,PixelFormats.Bgr24,null,pixels,w*3); bitmap.Freeze();
            var png=new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var output=new MemoryStream()) { png.Save(output); return new Dict { {"png",Convert.ToBase64String(output.ToArray())} }; }
        });
    }
}
