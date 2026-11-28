using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

internal partial class Desktop
{
    bool requestingHex, hexPreview;
    static string HexPage(byte[] bytes,long offset)
    {
        var text = new StringBuilder();
        for (int i = 0; i < bytes.Length; i += 16) {
            int length = Math.Min(16,bytes.Length-i);
            string hex = BitConverter.ToString(bytes,i,length).Replace('-',' ');
            string chars = new string(bytes.Skip(i).Take(length).Select(b => b >= 32 && b <= 126 ? (char)b : '.').ToArray());
            text.AppendLine((offset+i).ToString("X8") + "  " + hex.PadRight(47) + "  " + chars);
        }
        return text.ToString();
    }
    public sealed class Profile
    {
        public string Name { get; set; }
        public string Address { get; set; }
        public int Port { get; set; }
        public override string ToString() { return Name + "  ·  " + Address + ":" + Port; }
    }
    string ProfilePath { get { return Path.Combine(testMode ? folder : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"XbdmEV","profiles.json"); } }
    void SaveProfiles()
    {
        var menu = Get<ComboBox>("Profiles");
        SaveSettings(ProfilePath,menu.Items.Cast<Profile>().ToArray());
    }
    void SaveSettings(string path,object value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.WriteAllText(temp,json.Serialize(value));
            if (File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
        } finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    void BindBrowser()
    {
        var profiles = Get<ComboBox>("Profiles");
        if (File.Exists(ProfilePath)) {
            try {
                foreach (var p in json.Deserialize<Profile[]>(File.ReadAllText(ProfilePath)))
                    if (p != null && !string.IsNullOrWhiteSpace(p.Address)) profiles.Items.Add(p);
            } catch (Exception e) { Status("Could not load console profiles. " + e.Message,true); }
        }
        profiles.SelectionChanged += delegate {
            var p = profiles.SelectedItem as Profile;
            if (p == null) return;
            Get<TextBox>("HostInput").Text = p.Address;
            Get<TextBox>("PortInput").Text = p.Port.ToString();
            Get<TextBox>("ProfileName").Text = p.Name;
        };
        Click("SaveProfile",() => {
            string name = Text("ProfileName");
            IPAddress ip; int number;
            if (name == "" || !IPAddress.TryParse(Text("HostInput"),out ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
                ip.ToString() != Text("HostInput") || !int.TryParse(Text("PortInput"),out number) || number < 1 || number > 65535)
                throw new ArgumentException("Enter a profile name, an IPv4 address and a valid port.");
            var old = profiles.Items.Cast<Profile>().FirstOrDefault(p => string.Equals(p.Name,name,StringComparison.OrdinalIgnoreCase));
            if (old != null) profiles.Items.Remove(old);
            var profile = new Profile { Name=name, Address=ip.ToString(), Port=number };
            profiles.Items.Add(profile); profiles.SelectedItem = profile;
            SaveProfiles(); Status("Saved console profile.");
            return Task.FromResult(0);
        });
        Click("ForgetProfile",() => {
            if (profiles.SelectedItem == null) throw new ArgumentException("Choose a profile first.");
            profiles.Items.Remove(profiles.SelectedItem); SaveProfiles(); Status("Removed console profile.");
            return Task.FromResult(0);
        });
        Click("Discover",async () => {
            string name = Text("ProfileName");
            if (name.Length == 0 || name.Any(c => c < 32 || c > 126)) throw new ArgumentException("Enter the console's ASCII debug name.");
            var token = actionLimit.Token;
            var addresses = await Task.Run(() => Discover(name,IPAddress.Broadcast,new[]{730,731},token));
            if (addresses.Length != 1) throw new IOException(addresses.Length == 0 ? "No console replied with that name." : "Multiple consoles replied. Choose the intended address: " + string.Join(", ",addresses));
            Get<TextBox>("HostInput").Text = addresses[0]; Get<TextBox>("PortInput").Text = "730";
            Status("Found " + name + " at " + addresses[0] + ". Click Connect.");
        });
        var dark = Get<CheckBox>("DarkTheme");
        dark.Checked += delegate { ApplyTheme(true); }; dark.Unchecked += delegate { ApplyTheme(false); };
        var list = Get<ListView>("Entries");
        list.DragOver += (s,e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && host != null && currentFolder != null ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        list.Drop += (s,e) => {
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (currentFolder == null || host == null || paths == null || paths.Length == 0 || paths.Any(path => !File.Exists(path))) { Status("Drop PC files into an open Xbox folder.",true); return; }
            Get<TabItem>("Edit").IsSelected = true;
            var menu = Get<ComboBox>("EditOperation");
            menu.SelectedItem = menu.Items.Cast<Inspection>().First(x => (string)x.Spec["name"] == "upload_files");
            editInputs["sources"].Text = string.Join(Environment.NewLine,paths); editInputs["path"].Text = currentFolder;
            Status("Review the upload before applying it.");
        };
        Click("SearchFiles",async () => {
            string term = Text("SearchTerm");
            if (currentFolder == null || term == "") throw new ArgumentException("Open an Xbox folder and enter part of a filename.");
            var matches = await WithSession(host,port,client => {
                var hits = new List<Entry>();
                var pending = new Stack<string>(); pending.Push(currentFolder);
                while (pending.Count > 0) {
                    foreach (var entry in Children(client,pending.Pop())) {
                        if (entry.Kind == "Folder") pending.Push(entry.Path);
                        if (entry.Name.IndexOf(term,StringComparison.OrdinalIgnoreCase) >= 0) {
                            hits.Add(entry);
                            if (hits.Count >= 1000) return hits;
                        }
                    }
                }
                return hits;
            });
            list.Items.Clear(); ResetPreview(); nextPage = null;
            Get<Button>("MoreFiles").Visibility = Visibility.Collapsed;
            foreach (var hit in matches) list.Items.Add(hit);
            Get<TextBlock>("FileCount").Text = matches.Count + " matches" + (matches.Count == 1000 ? " (limit reached)" : "");
            Status("Search complete in " + currentFolder);
        });
    }
    internal static string[] Discover(string name,IPAddress destination,int[] ports,CancellationToken token)
    {
        var payload = Encoding.ASCII.GetBytes(name);
        var packet = new byte[] {1,checked((byte)payload.Length)}.Concat(payload).ToArray();
        var hosts = new HashSet<string>();
        using (var udp = new UdpClient(0)) {
            udp.EnableBroadcast = true; udp.Client.ReceiveTimeout = 150;
            foreach (int portNumber in ports) udp.Send(packet,packet.Length,new IPEndPoint(destination,portNumber));
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 1800) {
                token.ThrowIfCancellationRequested();
                IPEndPoint sender = null;
                try {
                    var reply = udp.Receive(ref sender);
                    if (ports.Contains(sender.Port) && reply.Length == payload.Length + 2 && reply[0] == 2 && reply[1] == payload.Length &&
                        string.Equals(Encoding.ASCII.GetString(reply,2,payload.Length),name,StringComparison.OrdinalIgnoreCase)) hosts.Add(sender.Address.ToString());
                } catch (SocketException e) { if (e.SocketErrorCode != SocketError.TimedOut && e.SocketErrorCode != SocketError.ConnectionReset) throw; }
            }
        }
        return hosts.ToArray();
    }
    static IEnumerable<Entry> Children(DownloadClient client,string parent)
    {
        foreach (string row in client.Rows("dirlist" + DownloadClient.PathArgument(parent))) {
            string name = DownloadClient.LocalName(Field(row,"name"));
            string child = parent.TrimEnd('\\') + "\\" + name;
            DownloadClient.PathArgument(child);
            yield return new Entry { Name=name, Path=child, Kind=Regex.IsMatch(Regex.Replace(row,@"""[^""]*""",""),@"(?:^|\s)directory(?:\s|$)",RegexOptions.IgnoreCase) ? "Folder" : "File" };
        }
    }
    void AddTreeItem(ItemsControl parent,string name,string path)
    {
        var item = new TreeViewItem { Header=name, Tag=path }; item.Items.Add("…"); parent.Items.Add(item);
        item.Expanded += async (s,e) => {
            if (e.OriginalSource != item || busy || item.Items.Count != 1 || !(item.Items[0] is string)) return;
            await Act(async () => {
                var children = await WithSession(host,port,client => Children(client,path).Where(c => c.Kind=="Folder").ToArray());
                item.Items.Clear(); foreach (var child in children) AddTreeItem(item,child.Name,child.Path);
                Status(path);
            });
        };
        item.Selected += async (s,e) => { if (e.OriginalSource == item && !busy) await Act(() => ListFolder(path,0)); };
    }
    async Task Reconnect(string address,string tcpPort)
    {
        var token = actionLimit.Token;
        for (int attempt=0;attempt<30;attempt++) {
            Status("Waiting for " + address + " to restart…");
            await Task.Delay(2000,token);
            try { await RunOperation("xbox_status",null,address,tcpPort); }
            catch (OperationCanceledException) { throw; }
            catch { continue; }
            host=address; port=tcpPort; Get<TextBlock>("ConnectionState").Text=address+"  ·  Connected";
            await Refresh(); return;
        }
        Status("Console is still offline. Click Connect when it is ready.",true);
    }
    void ApplyTheme(bool dark)
    {
        var keys = new[] { SystemColors.ControlBrushKey,SystemColors.WindowBrushKey,SystemColors.ControlTextBrushKey,SystemColors.WindowTextBrushKey };
        var colors = new[] { Color.FromRgb(46,48,51),Color.FromRgb(33,35,38),Colors.WhiteSmoke,Colors.WhiteSmoke };
        for (int i=0;i<keys.Length;i++) {
            if (dark) window.Resources[keys[i]] = new SolidColorBrush(colors[i]); else window.Resources.Remove(keys[i]);
        }
        window.SetResourceReference(Control.ForegroundProperty,SystemColors.ControlTextBrushKey);
    }
}
