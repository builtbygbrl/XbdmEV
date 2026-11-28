using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dict = System.Collections.Generic.Dictionary<string, object>;
using Path = System.IO.Path;

[assembly: AssemblyTitle("XbdmEV")]
[assembly: AssemblyProduct("XbdmEV")]

internal partial class Desktop
{
    readonly Window window;
    readonly string folder = AppDomain.CurrentDomain.BaseDirectory;
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 64000000 };
    readonly Dictionary<string, Control> inputs = new Dictionary<string, Control>();
    readonly Dictionary<string, TextBox> editInputs = new Dictionary<string, TextBox>();
    readonly Dictionary<string, ComboBox> editChoices = new Dictionary<string, ComboBox>();
    string openedPath, openedRevision;
    readonly bool testMode;
    string host, port, currentFolder, previewPath;
    int? nextPage;
    long? nextByte;
    byte[] capturedPng;
    bool busy, closePending;
    CancellationTokenSource actionLimit;
    string confirmedHost;
    DownloadClient inspector;
    string inspectionEndpoint;
    string ConfigPath { get { return Path.Combine(testMode ? Path.Combine(folder, "XbdmEV.exe") : folder, "xbox.json"); } }
    Task tabLoad = Task.FromResult(0);
    static int exitCode;

    [STAThread]
    static int Main(string[] args)
    {
        try {
            if (args.Length > 0 && (args[0] == "download" || args[0] == "upload")) return TransferCommand(args);
            if (args.Length > 0 && args[0] == "inspect") return InspectCommand(args);
            var app = new Application();
            var ui = new Desktop(args.Contains("--ui-test"));
            app.Run(ui.window);
        } catch (Exception e) {
            if (!args.Contains("--ui-test")) MessageBox.Show(e.Message, "XbdmEV");
            Console.Error.WriteLine(e);
            return 1;
        }
        return exitCode;
    }

    T Get<T>(string name) where T : class { return (T)window.FindName(name); }
    string Text(string name) { return Get<TextBox>(name).Text.Trim(); }
    void Status(string text, bool error = false)
    {
        var label = Get<TextBlock>("Status");
        label.Text = text;
        var log = Get<ListBox>("ActivityLog");
        if (log.Items.Count >= 500) log.Items.RemoveAt(0);
        log.Items.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + text);
        log.ScrollIntoView(log.Items[log.Items.Count-1]);
        label.Foreground = error && !SystemParameters.HighContrast ? Brushes.Firebrick : SystemColors.ControlTextBrush;
    }
    void Click(string name, Func<Task> action)
    {
        Get<Button>(name).Click += async delegate { await Act(action); };
    }
    async Task Act(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        actionLimit = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        Get<Button>("CancelWork").IsEnabled = Get<ComboBox>("EditOperation").Items.Count > 0;
        Get<Grid>("Body").IsEnabled = false;
        Status("Working…");
        try { await action(); }
        catch (Exception e) { Status(e.Message, true); }
        finally {
            if(inspector!=null && !inspector.AdvancedEnabled) Get<CheckBox>("Advanced").IsChecked=false;
            actionLimit.Dispose(); actionLimit = null;
            busy = false;
            Get<Button>("CancelWork").IsEnabled = false;
            Get<Grid>("Body").IsEnabled = true;
            if (closePending) window.Close();
        }
    }

    Desktop(bool testing)
    {
        testMode = testing;
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Window.xaml"))
            window = (Window)XamlReader.Load(stream);
        if (testing) { window.Opacity = 0; window.ShowInTaskbar = false; }
        BindTransfers();
        BindBrowser();
        BindMonitor();
        BindDebug();
        window.Closed += delegate { if (inspector != null) inspector.Dispose(); };
        Get<Button>("CancelWork").Click += delegate {
            Get<Button>("CancelWork").IsEnabled = false;
            Status("Canceling…");
            if (actionLimit != null) actionLimit.Cancel();
        };
        window.Closing += (s,e) => {
            if (!busy) return;
            e.Cancel = true;
            closePending = true;
            Status("Finishing cleanup before closing…");
            actionLimit.Cancel();
        };
        var tabs = Get<TabControl>("Tabs");
        tabs.SelectionChanged += (s, e) => {
            if (e.OriginalSource != tabs || busy) return;
            if (Get<TabItem>("Files").IsSelected && host != null && currentFolder == null && Get<ListView>("Entries").Items.Count == 0)
                tabLoad = Act(ListDrives);
        };
        foreach (var field in new[] { "HostInput", "PortInput" }) {
            Get<TextBox>(field).KeyDown += async (s, e) => {
                if (e.Key == Key.Enter) { e.Handled = true; await Act(Connect); }
            };
        }
        Click("Connect", Connect);
        Click("Refresh", Refresh);
        Click("Drives", ListDrives);
        Click("OpenPath", () => ListFolder(Text("PathInput"), 0));
        Click("MoreFiles", () => ListFolder(currentFolder, nextPage.Value));
        Click("Up", async () => {
            var path = (currentFolder ?? "").TrimEnd('\\');
            int split = path.LastIndexOf('\\');
            if (split < 0) await ListDrives(); else await ListFolder(path.Substring(0, split + 1), 0);
        });
        Click("Preview", () => ReadPreview(0));
        Click("NextChunk", () => ReadPreview(nextByte.Value));
        Click("FileDetails", async () => {
            var file = Selected();
            Get<TextBox>("FileOutput").Text = Display(await Read(file.Kind == "Drive" ? "drive_space" : "file_info",
                new Dict { { "path", file.Path } }));
            Status(file.Path);
        });
        Get<ListView>("Entries").MouseDoubleClick += async delegate { await Act(OpenSelected); };
        Get<ListView>("Entries").KeyDown += async (s, e) => {
            if (e.Key == Key.Enter) { e.Handled = true; await Act(OpenSelected); }
        };
        Get<ListView>("Entries").SelectionChanged += delegate { ResetPreview(); };
        Click("Capture", Capture);
        Click("Run", Inspect);
        Click("OpenText", OpenExistingText);
        Click("EditSupport", async () => {
            if (host == null) throw new Exception("Connect to your Xbox first.");
            var coverage = (Dict)await RunOperation("edit_support", new Dict(), host, port);
            string text = "Edit actions\n" + Display(coverage["actions"]) +
                "\n\nAdvertised commands without an app control\n" + Display(coverage["otherAdvertised"]);
            var report = new TextBox { IsReadOnly = true, Text = text, Padding = new Thickness(8),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap };
            new Window { Title = "Advertised edit support · " + host, Owner = window, Content = report,
                Width = 540, Height = 460, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
            Status("Read monitor help.");
        });
        Click("Apply", () => ApplyChange(ConfirmChange));
        Click("EditSelected", async () => {
            var entry = Selected();
            if (entry.Kind == "Drive") throw new Exception("Choose a file or folder below the drive root.");
            Get<TabItem>("Edit").IsSelected = true;
            var menu = Get<ComboBox>("EditOperation");
            menu.SelectedItem = menu.Items.Cast<Inspection>().First(x => (string)x.Spec["name"] == (entry.Kind == "File" ? "save_text" : "rename"));
            editInputs["path"].Text = entry.Path;
            if (entry.Kind == "File") await OpenExistingText();
        });
        Get<ComboBox>("EditOperation").SelectionChanged += delegate { ShowEditFields(); };
        Get<ComboBox>("Operation").SelectionChanged += delegate { ShowFields(); };
        Get<TextBox>("PathInput").KeyDown += async (s,e) => {
            if (e.Key == Key.Enter) await Act(() => ListFolder(Text("PathInput"), 0));
        };
        window.Loaded += async delegate {
            if (!testMode) { await Act(Initialize); return; }
            try { await Initialize(); await VerifyWindow(); }
            catch (Exception e) { Console.Error.WriteLine(e); exitCode = 1; }
            if (!closePending) window.Close();
        };
    }

    async Task Initialize()
    {
        Get<TextBox>("HostInput").Text = "";
        Get<TextBox>("PortInput").Text = "730";
        try {
            var config = json.Deserialize<Dict>(File.ReadAllText(ConfigPath));
            object value;
            int savedPort;
            if (config != null && config.TryGetValue("host", out value) && value is string)
                Get<TextBox>("HostInput").Text = (string)value;
            if (config != null && config.TryGetValue("port", out value) && int.TryParse(Convert.ToString(value), out savedPort) && savedPort > 0 && savedPort <= 65535)
                Get<TextBox>("PortInput").Text = savedPort.ToString();
        } catch (IOException) { } catch (UnauthorizedAccessException) { }
          catch (ArgumentException) { } catch (InvalidOperationException) { }
        var ops = (object[])await RunOperation("catalog", null, null, null);
        var menu = ops.Cast<Dict>().Where(x => (string)x["name"] != "xbox_screenshot")
            .Select(x => new Inspection { Spec = x, Label = Label(((string)x["name"]).Substring(5)) })
            .OrderBy(x => x.Label).ToList();
        Get<ComboBox>("Operation").ItemsSource = menu;
        Get<ComboBox>("Operation").SelectedItem = menu.First(x => (string)x.Spec["name"] == "xbox_system_info");
        var edits = (object[])await RunOperation("edit_catalog", null, null, null);
        var choices = edits.Cast<Dict>().Select(x => new Inspection { Spec = x, Label = (string)x["label"] }).ToList();
        Get<ComboBox>("EditOperation").ItemsSource = choices;
        Get<ComboBox>("EditOperation").SelectedIndex = 0;
        Status("Enter your Xbox address to connect.");
    }
    static string Label(string key)
    {
        var value = key.Replace('_', ' ');
        return char.ToUpperInvariant(value[0]) + value.Substring(1);
    }
    async Task<T> WithSession<T>(string address, string tcpPort, Func<DownloadClient,T> work)
    {
        if (address == null) throw new InvalidOperationException("Connect to your Xbox first.");
        var token = actionLimit == null ? CancellationToken.None : actionLimit.Token;
        token.ThrowIfCancellationRequested();
        string endpoint = address + ":" + tcpPort;
        IPAddress ip = IPAddress.Parse(address);
        if (!DownloadClient.IsLocal(ip) && address != confirmedHost) throw new InvalidOperationException("Confirm this Xbox address first.");
        if (inspector == null || inspectionEndpoint != endpoint) {
            if (inspector != null) inspector.Dispose();
            inspector = new DownloadClient(ip,int.Parse(tcpPort),token); inspectionEndpoint = endpoint;
        }
        inspector.SetCancellation(token);
        try { return await Task.Run(() => work(inspector)); }
        catch (OperationCanceledException) { throw new OperationCanceledException("Operation canceled or timed out."); }
        finally { inspector.SetCancellation(CancellationToken.None); }
    }
    async Task<object> RunOperation(string command, Dict args, string address, string tcpPort)
    {
        if (command == "catalog" || command == "edit_catalog") {
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(command+".json"),Encoding.UTF8))
                return json.DeserializeObject(reader.ReadToEnd());
        }
        if (command.StartsWith("xbox_",StringComparison.Ordinal))
            return await WithSession(address,tcpPort,client => client.Inspect(command.Substring(5),args ?? new Dict()));
        if (command == "open_text") return await WithSession(address,tcpPort,client => client.OpenText((string)args["path"]));
        var specs = Get<ComboBox>("EditOperation").Items.Cast<Inspection>().Select(x=>x.Spec).ToArray();
        if (command == "edit_support") return await WithSession(address,tcpPort,client => client.Support(specs));
        if (!command.StartsWith("edit_",StringComparison.Ordinal) || Get<CheckBox>("UnlockEdits").IsChecked != true)
            throw new InvalidOperationException("This session is read-only.");
        var spec = specs.Single(x => (string)x["name"] == command.Substring(5));
        if(spec.ContainsKey("advanced") && (bool)spec["advanced"] && Get<CheckBox>("Advanced").IsChecked!=true)
            throw new InvalidOperationException("Enable Advanced for this connection first.");
        return await WithSession(address,tcpPort,client => JournalEdit(address,tcpPort,spec,args,()=>client.Edit(spec,args),client));
    }
    Task<object> Read(string command, Dict args = null)
    {
        if (host == null) throw new Exception("Enter the Xbox IP and click Connect first.");
        return RunOperation("xbox_" + command, args ?? new Dict(), host, port);
    }
    async Task Connect()
    {
        string address = Text("HostInput"), tcpPort = Text("PortInput");
        IPAddress parsed;
        int number;
        if (!IPAddress.TryParse(address, out parsed) || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || parsed.ToString() != address)
            throw new Exception("Enter the Xbox IPv4 address, for example 192.168.1.20.");
        if (!int.TryParse(tcpPort, out number) || number < 1 || number > 65535)
            throw new Exception("Enter a port from 1 to 65535.");
        bool local = DownloadClient.IsLocal(parsed);
        if (!local && MessageBox.Show(window, "Connect to " + address + ":" + tcpPort + " outside the private network ranges? XBDM sends data and console commands without encryption or authentication.",
            "Confirm Xbox address", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        confirmedHost = local ? null : address;
        if (inspector != null) { inspector.Dispose(); inspector = null; }
        Get<CheckBox>("UnlockEdits").IsChecked = false;
        host = null;
        Get<TextBlock>("ConnectionState").Text = "Offline";
        ClearViews();
        await RunOperation("xbox_status", new Dict(), address, tcpPort);
        host = address; port = tcpPort;
        Get<TextBlock>("ConnectionState").Text = address + "  ·  Connected";
        TrySaveConfig(address, number);
        await Refresh();
        if (Get<TabItem>("Files").IsSelected) await ListDrives();
    }
    void TrySaveConfig(string address, int number)
    {
        var file = ConfigPath;
        var temp = Path.Combine(Path.GetDirectoryName(file), Guid.NewGuid().ToString("N")+".tmp");
        try {
            try {
                File.WriteAllText(temp, json.Serialize(new Dict { { "host", address }, { "port", number } }), new UTF8Encoding(false));
                if (File.Exists(file)) File.Replace(temp, file, null); else File.Move(temp, file);
            } finally { if (File.Exists(temp)) File.Delete(temp); }
        } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    void ClearViews()
    {
        ClearDebug();
        Get<TreeView>("Folders").Items.Clear();
        ClearMonitor();
        ShowEditFields();
        currentFolder = null; nextPage = null;
        Get<ListView>("Entries").Items.Clear();
        Get<TextBox>("PathInput").Clear(); Get<TextBox>("Result").Clear();
        Get<TextBlock>("FileCount").Text = "";
        Get<Button>("MoreFiles").Visibility = Visibility.Collapsed;
        ResetPreview();
        Get<Image>("Frame").Source = null;
        capturedPng = null;
        Get<Button>("SaveFrame").IsEnabled = false;
        Get<TextBlock>("CaptureHint").Visibility = Visibility.Visible;
        foreach (var key in new[] { "ConsoleName", "TitleInfo", "SystemInfo" }) Get<TextBlock>(key).Text = "—";
    }
    async Task Refresh()
    {
        await Read("status");
        foreach (var item in new[] { new[]{"ConsoleName","console_name"}, new[]{"TitleInfo","running_title"}, new[]{"SystemInfo","system_info"} }) {
            try { Get<TextBlock>(item[0]).Text = Display(await Read(item[1])); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Get<TextBlock>(item[0]).Text = e.Message; }
        }
        Status("Console details refreshed.");
    }
    string Display(object value)
    {
        var fields = value as Dict;
        if (fields != null) return string.Join(Environment.NewLine,fields.Select(kv => Label(kv.Key) + "    " + Display(kv.Value)));
        var rows = value as object[];
        if (rows != null) return rows.Length == 0 ? "(No records)" : string.Join(Environment.NewLine,rows.Select(Display));
        return Convert.ToString(value, CultureInfo.InvariantCulture);
    }
    public class Entry { public string Name { get; set; } public string Kind { get; set; } public string Path { get; set; } }
    static string Field(string line, string key)
    {
        var match = Regex.Match(line, "(?:^|\\s)" + key + "=(?:\"([^\"]+)\"|(\\S+))", RegexOptions.IgnoreCase);
        return match.Success ? (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value) : null;
    }
    async Task ListDrives()
    {
        var rows = (object[])await Read("list_drives");
        var list = Get<ListView>("Entries"); list.Items.Clear();
        currentFolder = null; nextPage = null; Get<TextBox>("PathInput").Clear();
        Get<Button>("MoreFiles").Visibility = Visibility.Collapsed;
        foreach (var row in rows) {
            var name = (Field((string)row,"drivename") ?? (string)row).TrimEnd(':','\\');
            list.Items.Add(new Entry { Name = name, Kind = "Drive", Path = name + ":\\" });
        }
        Get<TextBlock>("FileCount").Text = rows.Length + " drives";
        var tree = Get<TreeView>("Folders");
        tree.Items.Clear();
        foreach (Entry drive in list.Items) AddTreeItem(tree,drive.Name,drive.Path);
        Status("Double-click a drive to open it.");
    }
    async Task ListFolder(string path, int offset)
    {
        var result = (Dict)await Read("list_directory", new Dict { { "path", path }, { "offset", offset } });
        currentFolder = path.Replace('/','\\').TrimEnd('\\') + "\\";
        var list = Get<ListView>("Entries");
        if (offset == 0) { list.Items.Clear(); ResetPreview(); }
        foreach (string row in (object[])result["entries"]) {
            var name = Field(row, "name");
            if (name == null) continue;
            var flags = Regex.Replace(row, "\"[^\"]*\"", "");
            list.Items.Add(new Entry { Name = name, Kind = Regex.IsMatch(flags, @"(?:^|\s)directory(?:\s|$)", RegexOptions.IgnoreCase) ? "Folder" : "File", Path = currentFolder + name });
        }
        nextPage = result["nextOffset"] == null ? (int?)null : Convert.ToInt32(result["nextOffset"]);
        Get<TextBox>("PathInput").Text = currentFolder;
        Get<Button>("MoreFiles").Visibility = nextPage.HasValue ? Visibility.Visible : Visibility.Collapsed;
        Get<TextBlock>("FileCount").Text = list.Items.Count + " of " + result["total"] + " entries";
        Status(currentFolder);
    }
    Entry Selected()
    {
        var item = Get<ListView>("Entries").SelectedItem as Entry;
        if (item == null) throw new Exception("Select a drive, folder or file first.");
        return item;
    }
    async Task OpenSelected() {
        var item = Selected();
        if (item.Kind == "File") await ReadPreview(0); else await ListFolder(item.Path, 0);
    }
    void ResetPreview() {
        previewPath = null; nextByte = null;
        Get<TextBox>("FileOutput").Clear();
        Get<Button>("NextChunk").Visibility = Visibility.Collapsed;
    }
    async Task ReadPreview(long offset)
    {
        var item = Selected();
        if (item.Kind != "File") throw new Exception("Select a file for a text preview.");
        if (offset != 0 && item.Path != previewPath) throw new Exception("Open a preview of this file first.");
        bool hex = hexPreview && (offset != 0 || requestingHex);
        var result = (Dict)await Read("read_file", new Dict { { "path",item.Path }, { "offset",offset }, { "encoding",hex ? "base64" : "utf8" } });
        Get<TextBox>("FileOutput").Text = hex ? HexPage(Convert.FromBase64String((string)result["data"]),offset) : (string)result["data"];
        hexPreview = hex;
        previewPath = item.Path;
        nextByte = result["nextOffset"] == null ? (long?)null : Convert.ToInt64(result["nextOffset"]);
        Get<Button>("NextChunk").Visibility = nextByte.HasValue ? Visibility.Visible : Visibility.Collapsed;
        Status(item.Name + "  ·  Offset " + offset + "  ·  " + result["bytesRead"] + " of " + result["size"] + " bytes");
    }
    async Task Capture()
    {
        var result = (Dict)await Read("screenshot", new Dict { { "layout", Get<ComboBox>("Layout").SelectedIndex == 1 ? "linear" : "tiled" } });
        var bitmap = new BitmapImage();
        byte[] png = Convert.FromBase64String((string)result["png"]);
        using (var bytes = new MemoryStream(png)) {
            bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = bytes; bitmap.EndInit(); bitmap.Freeze();
        }
        Get<Image>("Frame").Source = bitmap;
        capturedPng = png;
        Get<Button>("SaveFrame").IsEnabled = true;
        Get<TextBlock>("CaptureHint").Visibility = Visibility.Collapsed;
        Status("Captured " + bitmap.PixelWidth + " × " + bitmap.PixelHeight + " pixels.");
    }
    public class Inspection { public string Label { get; set; } public Dict Spec { get; set; } }
    void ShowEditFields()
    {
        var op = Get<ComboBox>("EditOperation").SelectedItem as Inspection;
        var panel = Get<StackPanel>("EditArguments");
        panel.Children.Clear(); editInputs.Clear(); editChoices.Clear(); openedPath = null; openedRevision = null;
        if (op == null) return;
        Get<TextBlock>("EditHelp").Text = (string)op.Spec["description"];
        Get<Button>("OpenText").Visibility = (string)op.Spec["name"] == "save_text" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var pair in (Dict)op.Spec["fields"]) {
            var spec = (Dict)pair.Value;
            string kind = (string)spec["type"];
            if (kind == "internal") continue;
            string title = pair.Key == "sources" ? "PC source files" : pair.Key == "source" ? "PC source file" : pair.Key == "path" ? "Xbox path" : Label(pair.Key);
            if (spec.ContainsKey("enum")) {
                var choices = ((object[])spec["enum"]).Select(Convert.ToString).ToList();
                if (!((object[])op.Spec["required"]).Contains(pair.Key)) choices.Insert(0,"");
                var select = new ComboBox { ItemsSource = choices, SelectedIndex = 0 };
                panel.Children.Add(new System.Windows.Controls.Label { Content = title, Target = select });
                panel.Children.Add(select); editChoices.Add(pair.Key, select); continue;
            }
            var input = new TextBox();
            var caption = new System.Windows.Controls.Label { Content = title, Target = input, Padding = new Thickness(0,4,0,2) };
            panel.Children.Add(caption);
            var row = new DockPanel();
            if (kind == "file" || kind == "files") {
                bool multiple = kind == "files";
                if (multiple) { input.AcceptsReturn = true; input.MaxHeight = 110; input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; }
                var browse = new Button { Content = "Browse…", Margin = new Thickness(6,0,0,0) };
                browse.Click += delegate {
                    var dialog = new Microsoft.Win32.OpenFileDialog { CheckFileExists = true, Multiselect = multiple,
                        Title = multiple ? "Choose PC files" : "Choose a PC file" };
                    if (dialog.ShowDialog(window) == true) input.Text = string.Join(Environment.NewLine, dialog.FileNames);
                };
                DockPanel.SetDock(browse,Dock.Right); row.Children.Add(browse);
            }
            if (kind == "multiline") {
                input.AcceptsReturn = true; input.AcceptsTab = true; input.Height = 160;
                input.VerticalContentAlignment = VerticalAlignment.Top;
                input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                input.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
                input.FontFamily = new FontFamily("Consolas");
            }
            row.Children.Add(input); panel.Children.Add(row); editInputs.Add(pair.Key,input);
        }
    }
    async Task OpenExistingText()
    {
        if (host == null) throw new Exception("Connect to your Xbox first.");
        string path = editInputs["path"].Text.Trim();
        var doc = (Dict)await RunOperation("open_text", new Dict { { "path", path } }, host, port);
        editInputs["text"].Text = (string)doc["text"];
        openedPath = path; openedRevision = (string)doc["revision"];
        Status("Opened " + path);
    }
    bool ConfirmChange(string details) {
        return MessageBox.Show(window, details, "Confirm Xbox change", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    }
    async Task ApplyChange(Func<string,bool> confirm)
    {
        if (host == null) throw new Exception("Connect to your Xbox first.");
        if (Get<CheckBox>("UnlockEdits").IsChecked != true) throw new InvalidOperationException("Enable Allow edits for this connection first.");
        var op = (Inspection)Get<ComboBox>("EditOperation").SelectedItem;
        var args = new Dict();
        foreach (var pair in editInputs) {
            string key = pair.Key;
            var spec = (Dict)((Dict)op.Spec["fields"])[key];
            string value = key == "text" ? pair.Value.Text : pair.Value.Text.Trim();
            if (value == "" && key != "text") {
                if (((object[])op.Spec["required"]).Contains(key)) throw new Exception("Enter " + key + ".");
                continue;
            }
            if ((string)spec["type"] == "integer") {
                long num;
                if (!long.TryParse(value, out num) || num < Convert.ToInt64(spec["minimum"]) || num > Convert.ToInt64(spec["maximum"]))
                    throw new Exception("Enter a valid number for " + key + ".");
                args[key] = num;
            } else args[key] = value;
        }
        string name = (string)op.Spec["name"];
        foreach (var pair in editChoices) {
            string value = Convert.ToString(pair.Value.SelectedItem);
            if (value.Length > 0) args[pair.Key] = value;
        }
        var details = args.Select(kv => kv.Key == "text" ? "Text length: " + ((string)kv.Value).Length + " characters" : Label(kv.Key) + ": " + kv.Value);
        if (!confirm(op.Label + " on " + host + ":" + port + "?\n\n" + string.Join("\n", details))) { Status("Change canceled."); return; }
        if (name == "save_text" && openedRevision != null && Equals(args["path"],openedPath)) args["revision"] = openedRevision;
        var result = await RunOperation("edit_" + name, args, host, port);
        if (name == "save_text") {
            openedRevision = null;
            try { await OpenExistingText(); }
            catch (Exception e) { Status(Display(result) + " Reopen before editing again. " + e.Message, true); return; }
        }
        if (name == "restart" || name == "cold_restart" || name == "shutdown" || name == "launch_title") {
            if (inspector != null) { inspector.Dispose(); inspector = null; }
            string previousHost = host;
            Get<CheckBox>("UnlockEdits").IsChecked = false;
            host = null; ClearViews(); Get<TextBlock>("ConnectionState").Text = "Offline";
            if (name != "shutdown") { await Reconnect(previousHost,port); return; }
        } else if (args.ContainsKey("path")) {
            currentFolder = null; nextPage = null; Get<ListView>("Entries").Items.Clear();
            Get<TextBox>("PathInput").Clear(); Get<TextBlock>("FileCount").Text = "";
            Get<Button>("MoreFiles").Visibility = Visibility.Collapsed; ResetPreview();
        }
        Status(op.Label + " — " + Display(result));
    }
    void ShowFields()
    {
        var op = Get<ComboBox>("Operation").SelectedItem as Inspection;
        var panel = Get<WrapPanel>("Arguments"); panel.Children.Clear(); inputs.Clear();
        Get<TextBox>("Result").Clear();
        if (op == null) return;
        Get<TextBlock>("OpHelp").Text = (string)op.Spec["description"];
        foreach (var kv in (Dict)op.Spec["fields"]) {
            var spec = (Dict)kv.Value;
            var stack = new StackPanel { Margin = new Thickness(0,4,8,4) };
            var required = ((object[])op.Spec["required"]).Contains(kv.Key);
            stack.Children.Add(new TextBlock { Text = Label(kv.Key) + (required ? "" : " (optional)") });
            Control field = spec.ContainsKey("enum") ? (Control)new ComboBox { ItemsSource = spec["enum"] as object[], SelectedIndex = 0 } : new TextBox();
            field.Width = kv.Key == "path" ? 270 : 145;
            if (spec.ContainsKey("description")) field.ToolTip = spec["description"];
            stack.Children.Add(field); panel.Children.Add(stack); inputs.Add(kv.Key,field);
        }
    }
    async Task Inspect()
    {
        var op = (Inspection)Get<ComboBox>("Operation").SelectedItem;
        var args = new Dict();
        foreach (var kv in inputs) {
            var t = kv.Value as TextBox;
            var val = t != null ? t.Text.Trim() : Convert.ToString(((ComboBox)kv.Value).SelectedValue);
            if (val == "") {
                if (((object[])op.Spec["required"]).Contains(kv.Key)) throw new Exception("Enter " + Label(kv.Key) + ".");
                continue;
            }
            var spec = (Dict)((Dict)op.Spec["fields"])[kv.Key];
            if ((string)spec["type"] == "integer") {
                long n;
                if (!long.TryParse(val, out n)) throw new Exception("Enter a whole number for " + kv.Key + ".");
                args[kv.Key] = n;
            } else args[kv.Key] = val;
        }
        Get<TextBox>("Result").Text = Display(await Read(((string)op.Spec["name"]).Substring(5), args));
        Status(op.Label + " complete.");
    }
    async Task VerifyWindow()
    {
        // Exercise the real window against the loopback fixture. Never persist its address.
        if (Text("HostInput") != "" || Text("PortInput") != "730" || Get<ComboBox>("EditOperation").Items.Count == 0)
            throw new Exception("Missing config prevented initialization.");
        int discoveryPort=int.Parse(Environment.GetEnvironmentVariable("XBDMEV_UDP_TEST_PORT"));
        var ports=new[]{discoveryPort};
        var found=await Task.Run(()=>Discover("Lab Xbox",IPAddress.Loopback,ports,CancellationToken.None));
        var missing=await Task.Run(()=>Discover("Missing!",IPAddress.Loopback,ports,CancellationToken.None));
        if (!found.SequenceEqual(new[]{"127.0.0.1"}) || missing.Length!=0)
            throw new Exception("Debug-name discovery accepted the wrong response.");
        var profiles = Get<ComboBox>("Profiles");
        var fixture = profiles.Items.Cast<Profile>().Single(p => p.Name == "Saved fixture");
        profiles.SelectedItem = fixture;
        if (Text("HostInput") != "127.0.0.1" || Text("PortInput") != Environment.GetEnvironmentVariable("XBDMEV_TEST_PORT"))
            throw new Exception("Profile selection failed.");
        Get<TextBox>("ProfileName").Text = "Second fixture";
        Get<Button>("SaveProfile").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForWindowAction();
        await Connect();
        if (Get<TextBlock>("ConsoleName").Text != "Lab Xbox") throw new Exception("Overview failed.");
        if(Get<CheckBox>("Advanced").IsChecked==true) throw new Exception("Advanced must default off.");
        Get<TextBox>("MemoryAddress").Text="0x82000000"; Get<TextBox>("MemoryLength").Text="8";
        Get<Button>("ReadMemory").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForWindowAction();
        if(!Text("MemoryOutput").Contains("41 42 ?? 44")) throw new Exception("Memory UI did not render unmapped bytes.");
        Get<TextBox>("DebugThread").Text="1";
        Get<Button>("ReadContext").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForWindowAction();
        if(!Text("DebugOutput").Contains("msr=0x00009030")) throw new Exception("Thread context UI failed.");
        Get<Button>("WriteMemory").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await WaitForWindowAction();
        if(!Get<TextBlock>("Status").Text.Contains("unlock Advanced")) throw new Exception("Memory writes must start locked.");
        Get<CheckBox>("UnlockEdits").IsChecked=true; Get<CheckBox>("Advanced").IsChecked=true;
        await WaitForWindowAction();
        if(!inspector.AdvancedEnabled) throw new Exception("Advanced unlock failed.");
        Get<ComboBox>("EditOperation").SelectedItem=Get<ComboBox>("EditOperation").Items.Cast<Inspection>().First(x=>(string)x.Spec["name"]=="write_memory");
        editInputs["address"].Text="0x82000000"; editInputs["data"].Text="AA";
        await ApplyChange(details=>false);
        if(Get<TextBlock>("Status").Text!="Change canceled.") throw new Exception("Edit confirmation cancellation failed.");
        Get<CheckBox>("UnlockEdits").IsChecked=false;
        if(inspector.AdvancedEnabled || Get<CheckBox>("Advanced").IsChecked==true) throw new Exception("Read-only mode did not lock Advanced.");
        Get<Button>("DebugEvents").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var eventDeadline=Stopwatch.StartNew();
        while(!Text("DebugOutput").Contains("debugstr string=hello") && eventDeadline.ElapsedMilliseconds<3000) await Task.Delay(10);
        if(!Text("DebugOutput").Contains("debugstr string=hello")) throw new Exception("Background debugger events failed.");
        await Read("thread_context",new Dict{{"thread","1"}});
        StopDebugEvents();
        while(debugEventLimit!=null && eventDeadline.ElapsedMilliseconds<5000) await Task.Delay(10);
        if(debugEventLimit!=null) throw new Exception("Background event cancellation failed.");
        Get<TabItem>("Files").IsSelected = true;
        await tabLoad;
        var entries = Get<ListView>("Entries");
        entries.SelectedIndex = 0; await OpenSelected();
        entries.SelectedIndex = 0; await OpenSelected();
        if (Get<TextBox>("FileOutput").Text.Length == 0) throw new Exception("File preview failed.");
        requestingHex = hexPreview = true;
        await ReadPreview(0); requestingHex = false;
        if (!Get<TextBox>("FileOutput").Text.Contains("41 0D 0A 00 FF")) throw new Exception("Hex view failed.");
        if (Get<TreeView>("Folders").Items.Count != 1) throw new Exception("Drive tree failed.");
        var root = (TreeViewItem)Get<TreeView>("Folders").Items[0];
        root.IsExpanded = true;
        await WaitForWindowAction();
        if (!root.Items.Cast<object>().OfType<TreeViewItem>().Any(item => (string)item.Header=="Reports"))
            throw new Exception("Folder expansion failed.");
        Get<TextBox>("SearchTerm").Text = "nested";
        Get<Button>("SearchFiles").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForWindowAction();
        if (entries.Items.Cast<Entry>().Single().Path != @"Hdd1:\Reports\Nested.dat")
            throw new Exception("Recursive search failed.");
        var queued = new DownloadJob { Host=host, Port=port, Source=@"Hdd1:\Demo.bin", Target=Path.Combine(folder,"queued.bin") };
        Get<ListBox>("TransferJobs").Items.Add(queued);
        Get<Button>("RunQueue").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForWindowAction();
        if (queued.State!="Verified" || !File.ReadAllBytes(queued.Target).SequenceEqual(new byte[]{65,13,10,0,255}))
            throw new Exception("Queued download failed.");
        Get<TabItem>("Diagnostics").IsSelected = true; await Inspect();
        if (!Get<TextBox>("Result").Text.Contains("Xbox360")) throw new Exception("Inspection failed.");
        Get<TabItem>("Screen").IsSelected = true; await Capture();
        if (Get<Image>("Frame").Source == null) throw new Exception("Screen capture failed.");
        if (!Get<Button>("SaveFrame").IsEnabled) throw new Exception("Screenshot export unavailable.");
        SaveCapture(Path.Combine(folder,"export.png"));
        var sampleRows = (string[])await Read("read_counter",new Dict{{"name","Frame Time"},{"type",16}});
        var samples = new Queue<double>(); PlotSample(samples,"Frame Time",sampleRows);
        if (samples.Count != 1 || samples.Peek() != 32) throw new Exception("Counter graph failed.");
        var modules = (string[])await Read("loaded_modules");
        var sections = (Dict[])await Read("module_sections",new Dict{{"module",modules.Single()}});
        if ((string)sections.Single()["name"] != ".text") throw new Exception("Module sections failed.");
        if (Get<CheckBox>("UnlockEdits").IsChecked == true) throw new Exception("Expected a read-only session.");
        string resumeTarget=Path.Combine(folder,"verified.bin");
        var partials=new Dictionary<string,string>();
        using (var stop=new CancellationTokenSource())
        using (var interrupted=new DownloadClient(IPAddress.Loopback,int.Parse(port),stop.Token)) {
            try { await Task.Run(()=>interrupted.Download(@"Usb0:\resume.bin",resumeTarget,false,false,partials,(s,n,total)=>stop.Cancel())); }
            catch (OperationCanceledException) { }
            if (File.Exists(resumeTarget) || partials.Count!=1 || new FileInfo(partials.Values.Single()).Length!=32768) throw new Exception("Download cancellation failed.");
        }
        using (var resume=new DownloadClient(IPAddress.Loopback,int.Parse(port),CancellationToken.None)) {
            await Task.Run(()=>resume.Download(@"Usb0:\resume.bin",resumeTarget,false,false,partials,(s,n,total)=>{}));
            if (partials.Count!=0 || new FileInfo(resumeTarget).Length!=70000) throw new Exception("Download resume failed.");
        }
        using (var watch=new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        using (var events=new DownloadClient(IPAddress.Loopback,int.Parse(port),watch.Token)) {
            string received=null;
            try { await Task.Run(()=>events.Events(line=>{received=line; watch.Cancel();})); }
            catch (OperationCanceledException) { }
            if (received!="debugstr string=hello") throw new Exception("Debug event stream failed.");
        }
        await Act(async () => {
            var waiting = Read("monitor_version");
            await Task.Delay(350);
            Get<Button>("CancelWork").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await waiting;
        });
        if (!Get<TextBlock>("Status").Text.Contains("canceled") || !Get<Grid>("Body").IsEnabled)
            throw new Exception("Cancel failed to return control.");
        await Act(async () => {
            actionLimit.CancelAfter(350);
            await Read("monitor_version");
        });
        if (!Get<TextBlock>("Status").Text.Contains("timed out")) throw new Exception("Worker deadline failed.");
        await Read("status");
        await Act(async () => {
            var waiting = Read("monitor_version");
            await Task.Delay(350);
            window.Close();
            await waiting;
        });
    }
    async Task WaitForWindowAction()
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (busy && timer.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10);
        if (busy) throw new TimeoutException("Window action exceeded the test timeout.");
    }
}
