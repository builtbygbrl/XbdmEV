using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Dict = System.Collections.Generic.Dictionary<string,object>;

internal sealed partial class DownloadClient
{
    static readonly Dictionary<string,string> fixedActions = new Dictionary<string,string> {
        {"pause_title","stop"},{"continue_title","go"},{"restart","magicboot"},{"cold_restart","magicboot COLD"},{"shutdown","shutdown"},{"eject","dvdeject"}
    };
    static string ClockFields(string prefix,string value)
    {
        DateTimeOffset time=DateTimeOffset.UtcNow;
        if (value!=null && (!Regex.IsMatch(value,@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,3})?(?:Z|[+-]\d\d:\d\d)$") ||
            !DateTimeOffset.TryParse(value,CultureInfo.InvariantCulture,DateTimeStyles.None,out time))) throw new ArgumentException("Use an ISO timestamp with a timezone.");
        long ticks=time.ToFileTime();
        return prefix+"hi=0x"+(ticks>>32).ToString("x")+" "+prefix+"lo=0x"+((uint)ticks).ToString("x");
    }
    // Validate against the same embedded catalog that renders the form.
    internal object Edit(Dict spec,Dict args)
    {
        var fields=(Dict)spec["fields"];
        if (((object[])spec["required"]).Any(k=>!args.ContainsKey((string)k)) || args.Keys.Any(k=>!fields.ContainsKey(k)))
            throw new ArgumentException("Invalid edit arguments.");
        foreach (var pair in args) {
            var field=(Dict)fields[pair.Key];
            if ((string)field["type"]=="integer")
                Number(args,pair.Key,0,Convert.ToInt64(field["minimum"]),Convert.ToInt64(field["maximum"]));
            else if (!(pair.Value is string) || (field.ContainsKey("enum") && !((object[])field["enum"]).Contains(pair.Value))) throw new ArgumentException("Invalid "+pair.Key+".");
        }
        string name=(string)spec["name"], command;
        if (spec.ContainsKey("advanced") && (bool)spec["advanced"]) RequireAdvanced();
        if (fixedActions.TryGetValue(name,out command)) return Change(command);
        string path=args.ContainsKey("path") && name!="upload_files"?Item((string)args["path"]):null;
        switch (name) {
        case "save_text": return SaveText(args);
        case "upload": return Upload(path,(string)args["source"]);
        case "upload_files":
            string folder=((string)args["path"]).Replace('/','\\').TrimEnd('\\'); PathArgument(folder);
            var plan=((string)args["sources"]).Split(new[]{"\r\n","\n"},StringSplitOptions.None)
                .Select(s=>new {Source=s, Target=Item(folder+"\\"+Path.GetFileName(s))}).ToArray();
            if (plan.Select(p=>p.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=plan.Length) throw new IOException("Duplicate destination filename.");
            var completed=new List<string>();
            foreach (var file in plan) {
                try { completed.Add(Upload(file.Target,file.Source)); }
                catch (Exception e) { throw new IOException("Stopped at "+file.Target+". "+e.Message+"\n"+string.Join("\n",completed),e); }
            }
            return completed.ToArray();
        case "mkdir": return Change("mkdir"+PathArgument(path));
        case "rename": return MoveItem(path,(string)args["destination"]);
        case "delete_file": case "delete_folder": return Change("delete"+PathArgument(path)+(name=="delete_folder"?" DIR":""));
        case "resize": case "write_range": return Rewrite(name,path,args);
        case "set_name":
            string label=(string)args["name"];
            if (!Regex.IsMatch(label,@"\A[A-Za-z0-9_-]{1,63}\z")) throw new ArgumentException("Invalid console name.");
            return Change("dbgname"+QuotedName(label));
        case "set_clock": return Change("setsystime "+ClockFields("clock",args.ContainsKey("time")?(string)args["time"]:null));
        case "attributes":
            var list=new List<string>();
            if (args.ContainsKey("hidden")) list.Add("hidden="+((string)args["hidden"]=="On"?"1":"0"));
            if (args.ContainsKey("readOnly")) list.Add("readonly="+((string)args["readOnly"]=="On"?"1":"0"));
            if (args.ContainsKey("created")) list.Add(ClockFields("create",(string)args["created"]));
            if (args.ContainsKey("modified")) list.Add(ClockFields("change",(string)args["modified"]));
            if (list.Count==0) throw new ArgumentException("Choose an attribute to change.");
            return Change("setfileattributes"+PathArgument(path)+" "+string.Join(" ",list));
        case "color": return Change("setcolor name="+args["color"]);
        case "dump_mode": return Change("dumpmode "+args["mode"]);
        case "stop_on": case "no_stop_on": return Change((name=="stop_on"?"stopon ":"nostopon ")+args["event"]);
        case "suspend_thread": case "resume_thread": case "halt_thread": case "continue_thread":
            uint id=unchecked((uint)Number(args,"id",0,int.MinValue,uint.MaxValue));
            return Change(name.Split('_')[0]+" thread=0x"+id.ToString("x"));
        default: return DebugEdit(name,args);
        }
    }
    internal Dict Support(IEnumerable<Dict> specs)
    {
        var advertised=new HashSet<string>(Rows("help").Select(s=>s.Trim()),StringComparer.OrdinalIgnoreCase);
        var used=new HashSet<string>(simple.Values.Select(s=>s.Split(' ')[0]),StringComparer.OrdinalIgnoreCase);
        used.UnionWith("dirlist getfileattributes getfile drivefreespace xbeinfo modules modsections threadinfo querypc screenshot notify".Split(' '));
        var verbs=new Dictionary<string,string> { {"save_text","getfile getfileattributes sendfile rename delete"},{"upload","getfile getfileattributes sendfile rename delete"},
            {"upload_files","getfile getfileattributes sendfile rename delete"},{"mkdir","mkdir"},{"rename","rename"},{"delete_file","delete"},{"delete_folder","delete"},
            {"set_name","dbgname"},{"set_clock","setsystime"},{"attributes","setfileattributes"},{"color","setcolor"},{"dump_mode","dumpmode"},
            {"stop_on","stopon"},{"no_stop_on","nostopon"},{"resize","fileeof"},{"write_range","writefile"},
            {"write_memory","getmem setmem"},{"undo_memory","getmem setmem"},{"attach_debugger","debugger"},{"detach_debugger","debugger"},
            {"code_breakpoint","break"},{"clear_code_breakpoint","break"},{"data_breakpoint","break"},{"clear_data_breakpoint","break"},
            {"set_register","getcontext setcontext"},{"step_thread","isstopped getcontext setcontext continue go"},{"launch_title","magicboot"} };
        used.UnionWith("getmem walkmem isdebugger isstopped getcontext".Split(' '));
        var report=new List<string>();
        foreach (var spec in specs) {
            string name=(string)spec["name"],wire;
            if (!verbs.TryGetValue(name,out wire) && !fixedActions.TryGetValue(name,out wire)) wire=name.Split('_')[0];
            if (wire=="magicboot COLD") wire="magicboot";
            bool fallback=(name=="resize" || name=="write_range") && !advertised.Contains(wire);
            if (fallback) wire=verbs["upload"];
            var needed=wire.Split(' '); used.UnionWith(needed);
            var missing=needed.Where(v=>!advertised.Contains(v)).ToArray();
            report.Add(spec["label"]+" — "+(missing.Length!=0?"Not advertised: "+string.Join(", ",missing):fallback?"Whole-file replacement available":"Command advertised"));
        }
        return new Dict {{"actions",report.ToArray()},{"otherAdvertised",advertised.Except(used,StringComparer.OrdinalIgnoreCase).OrderBy(v=>v).ToArray()}};
    }
}
