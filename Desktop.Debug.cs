using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Dict = System.Collections.Generic.Dictionary<string,object>;

internal partial class Desktop
{
    CancellationTokenSource debugEventLimit;
    void StopDebugEvents() {if(debugEventLimit!=null) debugEventLimit.Cancel();}
    void ClearDebug()
    {
        StopDebugEvents();
        Get<CheckBox>("Advanced").IsChecked=false;
        Get<TextBox>("MemoryOutput").Clear();
        Get<TextBox>("DebugOutput").Clear();
    }
    void BindDebug()
    {
        window.Closed+=delegate {StopDebugEvents();};
        Get<Button>("DebugEvents").Click+=async delegate {
            if(debugEventLimit!=null) {StopDebugEvents(); return;}
            if(host==null) {Status("Connect first.",true);return;}
            var limit=new CancellationTokenSource(); debugEventLimit=limit;
            Get<Button>("DebugEvents").Content="Stop events";
            try {
                using(var client=new DownloadClient(System.Net.IPAddress.Parse(host),int.Parse(port),limit.Token))
                    await Task.Run(()=>client.Events(line=>window.Dispatcher.BeginInvoke((Action)(()=> {
                        if(debugEventLimit!=limit || limit.IsCancellationRequested) return;
                        AddSample(line);
                        var output=Get<TextBox>("DebugOutput");
                        if(output.Text.Length>64000) output.Text=output.Text.Substring(output.Text.Length-32000);
                        output.AppendText(DateTime.Now.ToLongTimeString()+"  "+line+Environment.NewLine); output.ScrollToEnd();
                    }))));
            } catch(OperationCanceledException) {} catch(Exception e) {Status("Debug events: "+e.Message,true);}
            finally {debugEventLimit=null; limit.Dispose(); Get<Button>("DebugEvents").Content="Start events";}
        };
        Get<CheckBox>("Advanced").Checked+=async delegate {
            if(busy || host==null || Get<CheckBox>("UnlockEdits").IsChecked!=true) {
                Get<CheckBox>("Advanced").IsChecked=false;
                Status("Connect and enable Allow edits before unlocking Advanced.",true); return;
            }
            await Act(async ()=> {
                await WithSession(host,port,client=>{client.Inspect("status",new Dict()); client.SetAdvanced(true); return true;});
                Status("Advanced enabled for this connection. Console changes still require confirmation.");
            });
        };
        Get<CheckBox>("Advanced").Unchecked+=delegate {if(inspector!=null) inspector.SetAdvanced(false);};
        Get<CheckBox>("UnlockEdits").Unchecked+=delegate {Get<CheckBox>("Advanced").IsChecked=false;};
        Click("ReadMemory",ReadMemoryView);
        Click("WatchMemory",async ()=> {
            for(;;) {await ReadMemoryView(); await Task.Delay(1000,actionLimit.Token);}
        });
        Click("NextMemory",async ()=> {
            uint address=DownloadClient.DebugWord(Text("MemoryAddress")),length=DownloadClient.DebugWord(Text("MemoryLength"));
            Get<TextBox>("MemoryAddress").Text="0x"+checked(address+length).ToString("X8"); await ReadMemoryView();
        });
        Click("MemoryRegions",async ()=>{Get<TextBox>("MemoryOutput").Text=Display(await Read("memory_regions")); Status("Memory regions: base, size, protection, physical address when available.");});
        Click("SearchMemory",async ()=> {
            var args=MemoryArguments(); args["length"]=DownloadClient.DebugWord(Text("SearchLength")); args["pattern"]=Text("MemoryPattern");
            Get<TextBox>("MemoryOutput").Text=Display(await Read("memory_search",args)); Status("Memory search complete. Results are limited to 1,000 addresses.");
        });
        Click("ReadContext",async ()=> {Get<TextBox>("DebugOutput").Text=Display(await Read("thread_context",new Dict{{"thread",Text("DebugThread")}}));});
        Click("DebugThreads",async ()=>{Get<TextBox>("DebugOutput").Text=Display(await Read("thread_ids"));});
        Click("DebugState",async ()=>{Get<TextBox>("DebugOutput").Text=Display(await Read("debugger_status"));});
        Click("DebugStopped",async ()=>{Get<TextBox>("DebugOutput").Text=Display(await Read("thread_stop",new Dict{{"thread",Text("DebugThread")}}));});
        Click("DebugStep",()=>DebugAction("step_thread",new Dict{{"thread",Text("DebugThread")}}));
        foreach(var pair in new[]{new[]{"DebugAttach","attach_debugger"},new[]{"DebugDetach","detach_debugger"},new[]{"DebugPause","pause_title"},new[]{"DebugContinue","continue_title"},new[]{"UndoMemory","undo_memory"}}) {
            string operation=pair[1]; Click(pair[0],()=>DebugAction(operation,new Dict()));
        }
        Click("WriteMemory",()=>DebugAction("write_memory",new Dict{{"address",Text("MemoryAddress")},{"data",Text("MemoryData")}}));
        Click("DebugEditForm",()=> {
            Get<TabItem>("Edit").IsSelected=true;
            Get<ComboBox>("EditOperation").SelectedItem=Get<ComboBox>("EditOperation").Items.Cast<Inspection>().First(x=>(string)x.Spec["name"]=="code_breakpoint");
            return Task.FromResult(0);
        });
    }
    Dict MemoryArguments() {return new Dict{{"address",Text("MemoryAddress")},{"length",DownloadClient.DebugWord(Text("MemoryLength"))}};}
    async Task ReadMemoryView()
    {
        var result=(Dict)await Read("memory",MemoryArguments());
        Get<TextBox>("MemoryOutput").Text=(string)result["display"]; Status("Memory refreshed at "+DateTime.Now.ToLongTimeString()+". ?? means unmapped.");
    }
    async Task DebugAction(string name,Dict args)
    {
        if(host==null || Get<CheckBox>("Advanced").IsChecked!=true || Get<CheckBox>("UnlockEdits").IsChecked!=true)
            throw new InvalidOperationException("Connect, enable Allow edits, then unlock Advanced.");
        if(!ConfirmChange(Label(name)+" on "+host+":"+port+"?\n\n"+Display(args))) {Status("Change canceled.");return;}
        var result=await RunOperation("edit_"+name,args,host,port);
        Get<TextBox>("DebugOutput").Text=Display(result); Status(Display(result));
    }
}
