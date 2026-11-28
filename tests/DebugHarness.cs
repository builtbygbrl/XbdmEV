using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Web.Script.Serialization;
using Dict=System.Collections.Generic.Dictionary<string,object>;

internal static class DebugHarness
{
    static int Main(string[] argv)
    {
        var json=new JavaScriptSerializer();
        var assembly=Assembly.LoadFrom(Path.GetFullPath(argv[0]));
        var type=assembly.GetType("DownloadClient");
        var flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
        var client=Activator.CreateInstance(type,flags,null,new object[]{IPAddress.Loopback,int.Parse(argv[1]),CancellationToken.None},null);
        object[] specs;
        using(var reader=new StreamReader(assembly.GetManifestResourceStream("edit_catalog.json"))) specs=(object[])json.DeserializeObject(reader.ReadToEnd());
        Action<Dict> record=entry=>File.AppendAllText(argv[2],json.Serialize(entry)+Environment.NewLine);
        type.GetField("DebugJournal",flags).SetValue(client,record);
        string line;
        while((line=Console.ReadLine())!=null) {
            try {
                var request=json.Deserialize<Dict>(line); string mode=(string)request["mode"];
                object result=null;
                var args=request.ContainsKey("args")?(Dict)request["args"]:new Dict();
                if(mode=="unlock") {
                    type.GetMethod("Inspect",flags).Invoke(client,new object[]{"status",new Dict()});
                    type.GetMethod("SetAdvanced",flags).Invoke(client,new object[]{true});
                } else if(mode=="disconnect") ((IDisposable)client).Dispose();
                else if(mode=="inspect") result=type.GetMethod("Inspect",flags).Invoke(client,new object[]{request["name"],args});
                else {
                    var spec=specs.Cast<Dict>().Single(s=>Equals(s["name"],request["name"]));
                    result=type.GetMethod("Edit",flags).Invoke(client,new object[]{spec,args});
                }
                Console.WriteLine(json.Serialize(new{ok=true,result}));
            } catch(Exception e) {while(e is TargetInvocationException)e=e.InnerException; Console.WriteLine(json.Serialize(new{ok=false,error=e.Message}));}
        }
        ((IDisposable)client).Dispose();return 0;
    }
}
