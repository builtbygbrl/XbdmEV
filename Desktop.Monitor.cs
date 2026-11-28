using System;
using System.Collections.Generic;
using System.Globalization;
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
using System.Windows.Shapes;
using Dict = System.Collections.Generic.Dictionary<string,object>;

internal partial class Desktop
{
    void ClearMonitor()
    {
        Get<Polyline>("Graph").Points=new PointCollection();
        Get<TextBlock>("GraphLabel").Text="";
        Get<ListBox>("MonitorRows").Items.Clear();
    }
    void BindMonitor()
    {
        Click("WatchThreads",async () => {
            ClearMonitor();
            var list=Get<ListBox>("MonitorRows");
            Status("Watching threads. Choose Cancel to stop.");
            for (;;) {
                var ids=(string[])await Read("thread_ids");
                list.Items.Clear();
                foreach (var id in ids) list.Items.Add(id);
                Get<TextBlock>("GraphLabel").Text=ids.Length+" threads · "+DateTime.Now.ToLongTimeString();
                await Task.Delay(1000,actionLimit.Token);
            }
        });
        Click("WatchCounter",async () => {
            string name=Text("CounterName"), type=Text("CounterType");
            uint number = type.StartsWith("0x",StringComparison.OrdinalIgnoreCase) ? Convert.ToUInt32(type,16) : uint.Parse(type);
            if (name.Length==0) throw new ArgumentException("Enter a counter from Diagnostics → Performance counters.");
            var samples=new Queue<double>();
            ClearMonitor();
            Status("Sampling "+name+" once per second. Choose Cancel to stop.");
            for (;;) {
                var rows=(string[])await Read("read_counter",new Dict{{"name",name},{"type",number}});
                PlotSample(samples,name,rows);
                await Task.Delay(1000,actionLimit.Token);
            }
        });
        Click("WatchEvents",async () => {
            if (host==null) throw new InvalidOperationException("Connect to your Xbox first.");
            var token=actionLimit.Token;
            ClearMonitor(); Status("Listening for XBDM events. Choose Cancel to stop.");
            using (var client=new DownloadClient(IPAddress.Parse(host),int.Parse(port),token)) {
                await Task.Run(() => client.Events(line => window.Dispatcher.Invoke((Action)(() => AddSample(line)))));
            }
        });
    }
    void AddSample(string line)
    {
        var list=Get<ListBox>("MonitorRows");
        if (list.Items.Count>=500) list.Items.RemoveAt(0);
        list.Items.Add(DateTime.Now.ToLongTimeString()+"  "+line); list.ScrollIntoView(list.Items[list.Items.Count-1]);
    }
    void PlotSample(Queue<double> samples,string name,string[] rows)
    {
        string reply=string.Join(" ",rows);
        var match=Regex.Match(reply,@"(?:^|\s)(?:value|count|counts|countvalue)=(0x[0-9a-fA-F]+|[-+]?\d+(?:\.\d+)?)(?:\s|$)",RegexOptions.IgnoreCase);
        string field=match.Success?match.Groups[1].Value:reply.Trim();
        double value;
        if (field.StartsWith("0x",StringComparison.OrdinalIgnoreCase)) value=Convert.ToUInt64(field,16);
        else if (!double.TryParse(field,NumberStyles.Float,CultureInfo.InvariantCulture,out value) || double.IsNaN(value) || double.IsInfinity(value))
            throw new InvalidDataException("Unrecognized counter sample: "+reply);
        if (samples.Count==60) samples.Dequeue();
        samples.Enqueue(value);
        double min=samples.Min(), max=samples.Max();
        var points=new PointCollection();
        foreach (double n in samples) points.Add(new Point(points.Count*10,max==min?45:88-86*(n-min)/(max-min)));
        Get<Polyline>("Graph").Points=points;
        Get<TextBlock>("GraphLabel").Text=name+"   "+value+"   ·   min "+min+"   max "+max;
        AddSample(reply);
    }
}

internal sealed partial class DownloadClient
{
    internal void Events(Action<string> receive)
    {
        Open();
        var local=(IPEndPoint)socket.Client.LocalEndPoint;
        var listener=new TcpListener(local.Address,0);
        listener.Start(1);
        try {
            int callback=((IPEndPoint)listener.LocalEndpoint).Port;
            string status=Request("notify reconnectport="+callback,reply=>reply,false);
            if (status.StartsWith("205-") || status.StartsWith("205 ")) {
                listener.Stop();
                socket.ReceiveTimeout=0;
                ReadEvents(input,receive);
                return;
            }
            Expect(status,200);
            using (cancel.Register(listener.Stop)) {
                var timer=System.Diagnostics.Stopwatch.StartNew();
                for (;;) {
                    cancel.ThrowIfCancellationRequested();
                    if (!listener.Pending()) {
                        if (timer.ElapsedMilliseconds>=8000) throw new IOException("The monitor did not open the notification connection.");
                        cancel.WaitHandle.WaitOne(50); continue;
                    }
                    using (var peer=listener.AcceptTcpClient()) {
                        if (!((IPEndPoint)peer.Client.RemoteEndPoint).Address.Equals(host)) continue;
                        using (cancel.Register(peer.Close))
                        using (var stream=new BufferedStream(peer.GetStream())) {
                            ReadEvents(stream,receive);
                        }
                    }
                }
            }
        } catch { cancel.ThrowIfCancellationRequested(); throw; }
        finally { listener.Stop(); }
    }
    void ReadEvents(Stream stream,Action<string> receive)
    {
        var line=new StringBuilder();
        for (;;) {
            cancel.ThrowIfCancellationRequested();
            int b=stream.ReadByte();
            if (b<0) throw new EndOfStreamException("The monitor ended the notification stream.");
            if (b==10) { receive(line.ToString().TrimEnd('\r')); line.Clear(); }
            else if (line.Length>=16384) throw new InvalidDataException("Oversized notification.");
            else line.Append((char)b);
        }
    }
}
