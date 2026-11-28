using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using Dict = System.Collections.Generic.Dictionary<string, object>;

internal partial class Desktop
{
    public sealed class DownloadJob
    {
        public string Host { get; set; }
        public string Port { get; set; }
        public string Source { get; set; }
        public string Target { get; set; }
        public string State { get; set; }
        public bool Folder { get; set; }
        public Dictionary<string,string> Partials { get; set; }
        public DownloadJob() { State="Queued"; Partials=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase); }
        public override string ToString() { return State + "   " + Host + "   " + Source + " → " + Target; }
    }
    static void Discard(Dictionary<string,string> partials)
    {
        foreach (var pair in partials) {
            DownloadClient.CheckStage(pair.Key,pair.Value);
            File.Delete(pair.Value);
        }
        partials.Clear();
    }
    static object JournalEdit(string address,string tcpPort,Dict spec,Dict args,Func<object> apply,DownloadClient client=null)
    {
        string dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"XbdmEV","journal");
        Directory.CreateDirectory(dir);
        string name=DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff")+"-"+Guid.NewGuid().ToString("N")+".jsonl";
        var serializer=new System.Web.Script.Serialization.JavaScriptSerializer();
        var parameters=args.Where(p=>p.Key!="text" && p.Key!="revision").ToDictionary(p=>p.Key,p=>p.Value);
        using (var file=new FileStream(Path.Combine(dir,name),FileMode.CreateNew,FileAccess.Write,FileShare.Read))
        using (var journal=new StreamWriter(file,new UTF8Encoding(false))) {
            Action<object> append=record=>{ journal.WriteLine(serializer.Serialize(record)); journal.Flush(); file.Flush(true); };
            append(new { utc=DateTime.UtcNow.ToString("o"),state="requested",host=address,port=tcpPort,action=spec["name"],parameters });
            object result;
            if(client!=null) client.DebugJournal=record=>append(record);
            try { result=apply(); }
            catch (Exception e) { append(new {utc=DateTime.UtcNow.ToString("o"),state="interrupted",detail=e.Message}); throw; }
            finally { if(client!=null) client.DebugJournal=null; }
            append(new {utc=DateTime.UtcNow.ToString("o"),state="completed",detail=result});
            return result;
        }
    }
    static int TransferCommand(string[] args)
    {
        try {
            bool upload=args[0]=="upload";
            string flag=upload?"--allow-edits":"--folder";
            if (args.Length < 5 || args.Skip(5).Any(x => x != flag && x != "--confirm-host=" + args[1]))
                throw new ArgumentException("Usage: download IP PORT XBOX_PATH PC_PATH [--folder] or upload IP PORT PC_PATH XBOX_PATH --allow-edits.");
            if (upload && !args.Skip(5).Contains("--allow-edits")) throw new ArgumentException("Uploads require --allow-edits for this invocation.");
            IPAddress ip; int number;
            if (!IPAddress.TryParse(args[1],out ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || ip.ToString() != args[1] ||
                !int.TryParse(args[2],out number) || number < 1 || number > 65535) throw new ArgumentException("Enter an IPv4 address and port.");
            if (!DownloadClient.IsLocal(ip) && !args.Contains("--confirm-host=" + args[1]))
                throw new ArgumentException("XBDM is unencrypted and unauthenticated. Confirm this address with --confirm-host=" + ip);
            var partials = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            using (var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15)))
            using (var client = new DownloadClient(ip,number,limit.Token)) {
                ConsoleCancelEventHandler stop = (s,e) => { e.Cancel = true; limit.Cancel(); };
                Console.CancelKeyPress += stop;
                try {
                    if (upload) {
                        object[] catalog;
                        using (var reader=new StreamReader(typeof(Desktop).Assembly.GetManifestResourceStream("edit_catalog.json")))
                            catalog=(object[])new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(reader.ReadToEnd());
                        var spec=catalog.Cast<Dict>().Single(s=>(string)s["name"]=="upload");
                        var fields=new Dict{{"source",args[3]},{"path",args[4]}};
                        Console.WriteLine(JournalEdit(args[1],args[2],spec,fields,()=>client.Edit(spec,fields)));
                    } else Console.WriteLine(client.Download(args[3],args[4],args.Contains("--folder"),false,partials,(name,n,size) => {}));
                }
                finally { Console.CancelKeyPress -= stop; Discard(partials); }
            }
            return 0;
        } catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
    }
    static int InspectCommand(string[] argv)
    {
        try {
            var serializer=new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength=64000000 };
            object[] catalog;
            using (var reader=new StreamReader(typeof(Desktop).Assembly.GetManifestResourceStream("catalog.json")))
                catalog=(object[])serializer.DeserializeObject(reader.ReadToEnd());
            if (argv.Length==2 && argv[1]=="catalog") { Console.WriteLine(serializer.Serialize(catalog)); return 0; }
            if (argv.Length<4 || argv.Length>5 || (argv.Length==5 && argv[4]!="--confirm-host="+argv[1])) throw new ArgumentException("Usage: inspect IP PORT OPERATION. Supply a JSON object on standard input.");
            IPAddress ip; int number;
            if (!IPAddress.TryParse(argv[1],out ip) || ip.AddressFamily!=System.Net.Sockets.AddressFamily.InterNetwork || ip.ToString()!=argv[1] ||
                !int.TryParse(argv[2],out number) || number<1 || number>65535) throw new ArgumentException("Invalid endpoint.");
            if (!DownloadClient.IsLocal(ip) && argv.Length!=5) throw new ArgumentException("Confirm the unencrypted endpoint with --confirm-host="+ip);
            string name=argv[3];
            var spec=catalog.Cast<Dict>().SingleOrDefault(s=>(string)s["name"]==name);
            if (spec==null) throw new ArgumentException("Unknown inspection.");
            var args=new Dict();
            if (Console.IsInputRedirected) {
                var chars=new char[65537]; int count=Console.In.ReadBlock(chars,0,chars.Length);
                if (count==chars.Length) throw new ArgumentException("Request too large.");
                if (count!=0) args=serializer.Deserialize<Dict>(new string(chars,0,count));
            }
            var fields=(Dict)spec["fields"];
            if (args==null || args.Keys.Any(k=>!fields.ContainsKey(k)) || ((object[])spec["required"]).Any(k=>!args.ContainsKey((string)k)))
                throw new ArgumentException("Invalid inspection arguments.");
            foreach (var pair in args) {
                var field=(Dict)fields[pair.Key];
                if ((string)field["type"]=="integer") {
                    if (!(pair.Value is long) && !(pair.Value is int)) throw new ArgumentException("Expected a whole number.");
                    var n=Convert.ToInt64(pair.Value);
                    if ((field.ContainsKey("minimum") && n<Convert.ToInt64(field["minimum"])) || (field.ContainsKey("maximum") && n>Convert.ToInt64(field["maximum"])))
                        throw new ArgumentException("Invalid "+pair.Key+".");
                } else if (!(pair.Value is string) || (field.ContainsKey("enum") && !((object[])field["enum"]).Contains(pair.Value))) throw new ArgumentException("Invalid "+pair.Key+".");
            }
            using (var limit=new CancellationTokenSource(TimeSpan.FromMinutes(15)))
            using (var client=new DownloadClient(ip,number,limit.Token)) {
                using (var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)))
                    output.WriteLine(serializer.Serialize(client.Inspect(name.Substring(5),args)));
            }
            return 0;
        } catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
    }
    void BindTransfers()
    {
        var jobs = Get<ListBox>("TransferJobs");
        string queueFile=Path.Combine(Path.GetDirectoryName(ProfilePath),"downloads.json");
        Action persist=()=> {
            if (!testMode) SaveSettings(queueFile,jobs.Items.Cast<DownloadJob>().ToArray());
        };
        if (!testMode && File.Exists(queueFile)) {
            try {
                foreach (var job in json.Deserialize<DownloadJob[]>(File.ReadAllText(queueFile))) {
                    if (job==null || job.Partials==null || string.IsNullOrEmpty(job.Target)) throw new InvalidDataException("Invalid queued destination.");
                    foreach (var pair in job.Partials) DownloadClient.CheckStage(pair.Key,pair.Value);
                    if (job.State=="Downloading") job.State="Stopped";
                    jobs.Items.Add(job);
                }
            } catch (Exception e) { Status("Could not restore download queue. "+e.Message,true); }
        }
        Get<Button>("QueueDownload").Click += delegate {
            try {
                if (host == null) throw new InvalidOperationException("Connect to your Xbox first.");
                var items = Get<ListView>("Entries").SelectedItems.Cast<Entry>().ToArray();
                if (items.Length == 0) throw new InvalidOperationException("Select files or folders to download.");
                using (var picker = new System.Windows.Forms.FolderBrowserDialog { Description = "Choose the PC folder for the selected Xbox items" }) {
                    if (picker.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                    foreach (var item in items) {
                        string name = DownloadClient.LocalName(item.Name);
                        jobs.Items.Add(new DownloadJob { Host = host, Port = port, Source = item.Path, Folder = item.Kind != "File", Target = Path.Combine(picker.SelectedPath,name) });
                    }
                }
                persist();
                Get<TabItem>("Transfers").IsSelected = true;
                Status("Downloads queued. Choose Start / resume.");
            } catch (Exception e) { Status(e.Message,true); }
        };
        Get<Button>("RemoveJob").Click += delegate {
            var job = jobs.SelectedItem as DownloadJob;
            if (job == null) return;
            try { Discard(job.Partials); jobs.Items.Remove(job); persist(); } catch (Exception e) { Status(e.Message,true); }
        };
        Click("RunQueue", async () => {
            foreach (var job in jobs.Items.Cast<DownloadJob>().ToArray()) {
                if (job.State == "Verified") continue;
                if (job.Host != host || job.Port != port) throw new InvalidOperationException("Connect to the queued Xbox at " + job.Host + ":" + job.Port + " to resume.");
                var last = System.Diagnostics.Stopwatch.StartNew();
                Action<string,long,long> progress = (name,n,size) => {
                    if (last.ElapsedMilliseconds < 100 && n < size) return;
                    last.Restart();
                    window.Dispatcher.Invoke((Action)(() => {
                        Get<ProgressBar>("TransferProgress").Value = size == 0 ? 100 : 100.0 * n / size;
                        Get<TextBlock>("TransferDetail").Text = name + "   " + n + " / " + size + " bytes";
                    }));
                };
                job.State = "Downloading"; jobs.Items.Refresh();
                try {
                    await WithSession(host,port,client => {
                        client.StageChanged=()=>window.Dispatcher.Invoke(persist);
                        try { return client.Download(job.Source,job.Target,job.Folder,false,job.Partials,progress); }
                        finally { client.StageChanged=null; }
                    });
                    job.State = "Verified"; Status("Verified " + job.Target);
                } catch { job.State = "Stopped"; throw; }
                finally { jobs.Items.Refresh(); persist(); }
            }
        });
        Click("Hex", async () => {
            requestingHex = hexPreview = true;
            try { await ReadPreview(0); } finally { requestingHex = false; }
        });
        Get<Button>("SaveFrame").Click += delegate {
            try {
                var dialog = new Microsoft.Win32.SaveFileDialog { FileName = "Xbox capture.png", Filter = "PNG image|*.png", DefaultExt = ".png" };
                if (dialog.ShowDialog(window) != true) return;
                SaveCapture(dialog.FileName);
                Status("Saved " + dialog.FileName);
            } catch (Exception e) { Status(e.Message,true); }
        };
    }
    void SaveCapture(string destination)
    {
        if (capturedPng == null) throw new InvalidOperationException("Capture a screenshot first.");
        var temp = Path.Combine(Path.GetDirectoryName(destination), Guid.NewGuid().ToString("N") + ".tmp");
        try {
            using (var output = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                output.Write(capturedPng,0,capturedPng.Length);
            if (File.Exists(destination)) File.Replace(temp,destination,null);
            else File.Move(temp,destination);
        } finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
