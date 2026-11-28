using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Dict = System.Collections.Generic.Dictionary<string,object>;

internal sealed partial class DownloadClient
{
    internal Action<Dict> DebugJournal;
    bool advanced;
    internal bool AdvancedEnabled { get { return advanced; } }
    readonly Stack<MemoryUndo> memoryUndo = new Stack<MemoryUndo>();
    sealed class MemoryUndo { internal uint Address; internal byte[] Before, After; }
    internal void SetAdvanced(bool enabled) { advanced=enabled; }
    void ResetDebugSession() { advanced=false; memoryUndo.Clear(); }
    internal void RequireAdvanced()
    {
        CheckConnection();
        if (!advanced || socket==null) throw new InvalidOperationException("Enable Advanced again for this connection.");
    }
    internal static uint DebugWord(string value)
    {
        uint n;
        bool hex=value.StartsWith("0x",StringComparison.OrdinalIgnoreCase);
        if (!uint.TryParse(hex?value.Substring(2):value,hex?NumberStyles.AllowHexSpecifier:NumberStyles.None,CultureInfo.InvariantCulture,out n))
            throw new ArgumentException("Enter a 32-bit decimal number or 0x-prefixed hexadecimal number.");
        return n;
    }
    static uint ArgWord(Dict args,string key) { return DebugWord(Convert.ToString(args[key],CultureInfo.InvariantCulture)); }
    internal static byte[] DebugBytes(string value)
    {
        string hex=Regex.Replace(value,@"\s","");
        if (hex.Length==0 || hex.Length>8192 || hex.Length%2!=0 || !Regex.IsMatch(hex,@"\A[0-9a-fA-F]+\z"))
            throw new ArgumentException("Enter 1 to 4096 bytes as hexadecimal pairs.");
        return Enumerable.Range(0,hex.Length/2).Select(i=>Convert.ToByte(hex.Substring(i*2,2),16)).ToArray();
    }
    static string HexBytes(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-",""); }
    static void MemoryRange(uint address,long length)
    {
        if (length<1 || (ulong)address+(ulong)length>0x100000000UL) throw new ArgumentException("Memory range exceeds the 32-bit address space.");
    }
    internal byte?[] Memory(uint address,int length)
    {
        MemoryRange(address,length);
        if (length>65536) throw new ArgumentException("Read at most 65536 bytes at a time.");
        var result=new byte?[length];
        for (int pos=0;pos<length;) {
            cancel.ThrowIfCancellationRequested();
            int count=Math.Min(1024,length-pos);
            string hex=string.Concat(Rows("getmem addr=0x"+((ulong)address+(uint)pos).ToString("x8")+" length=0x"+count.ToString("x")).Select(s=>s.Trim()));
            if (hex.Length==0 || hex.Length%2!=0 || hex.Length>count*2) throw new InvalidDataException("Invalid memory response length.");
            for (int i=0;i<hex.Length;i+=2) {
                string pair=hex.Substring(i,2); byte value;
                if (pair=="??") result[pos++]=null;
                else if (byte.TryParse(pair,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out value)) result[pos++]=value;
                else throw new InvalidDataException("Invalid memory byte in monitor response.");
            }
        }
        return result;
    }
    byte[] MappedMemory(uint address,int length)
    {
        var bytes=Memory(address,length);
        if (bytes.Any(b=>!b.HasValue)) throw new IOException("The memory range contains unmapped bytes.");
        return bytes.Select(b=>b.Value).ToArray();
    }
    internal Dict MemoryView(uint address,int length)
    {
        var bytes=Memory(address,length); var text=new StringBuilder();
        for (int i=0;i<bytes.Length;i+=16) {
            text.Append(((ulong)address+(uint)i).ToString("X8")).Append("  ");
            for(int j=0;j<16;j++) text.Append(i+j>=bytes.Length?"   ":bytes[i+j].HasValue?bytes[i+j].Value.ToString("X2")+" ":"?? ");
            text.Append(" ");
            for(int j=i;j<Math.Min(i+16,bytes.Length);j++) text.Append(!bytes[j].HasValue?'?':bytes[j]>=32 && bytes[j]<=126?(char)bytes[j].Value:'.');
            text.AppendLine();
        }
        return new Dict{{"address",address},{"length",length},{"hex",string.Concat(bytes.Select(b=>b.HasValue?b.Value.ToString("X2"):"??"))},{"display",text.ToString()}};
    }
    internal Dict SearchMemory(uint address,int length,byte[] pattern)
    {
        MemoryRange(address,length);
        if(length>16777216) throw new ArgumentException("Search at most 16 MiB per request.");
        var hits=new List<string>(); var carry=new byte?[0]; int skipped=0;
        for(int pos=0;pos<length;) {
            cancel.ThrowIfCancellationRequested();
            int count=Math.Min(4096,length-pos); var page=Memory(checked(address+(uint)pos),count);
            skipped+=page.Count(b=>!b.HasValue);
            var block=carry.Concat(page).ToArray();
            for(int i=0;i<=block.Length-pattern.Length;i++) {
                bool match=true;
                for(int j=0;j<pattern.Length;j++) if(block[i+j]!=pattern[j]) {match=false;break;}
                if(match) {
                    hits.Add("0x"+((ulong)address+(uint)pos-(uint)carry.Length+(uint)i).ToString("X8"));
                    if(hits.Count==1000) return new Dict{{"matches",hits.ToArray()},{"truncated",true},{"unmappedBytes",skipped}};
                }
            }
            carry=block.Skip(Math.Max(0,block.Length-pattern.Length+1)).ToArray(); pos+=count;
        }
        return new Dict{{"matches",hits.ToArray()},{"truncated",false},{"unmappedBytes",skipped}};
    }
    void RecordDebug(Dict record)
    {
        if(DebugJournal==null) throw new InvalidOperationException("A durable edit journal is required.");
        DebugJournal(record);
    }
    void WriteMemory(uint address,byte[] bytes)
    {
        for(int pos=0;pos<bytes.Length;pos+=64) {
            RequireAdvanced();
            var part=bytes.Skip(pos).Take(64).ToArray();
            Change("setmem addr=0x"+checked(address+(uint)pos).ToString("x8")+" data="+HexBytes(part));
        }
        if(!MappedMemory(address,bytes.Length).SequenceEqual(bytes)) throw new IOException("Memory write verification failed; use the journal before-image for recovery.");
    }
    internal object DebugEdit(string name,Dict args)
    {
        RequireAdvanced();
        switch(name) {
        case "write_memory": {
            uint address=ArgWord(args,"address"); byte[] after=DebugBytes((string)args["data"]); MemoryRange(address,after.Length);
            byte[] before=MappedMemory(address,after.Length); RequireAdvanced();
            if(memoryUndo.Count>=256) throw new InvalidOperationException("Session undo limit reached (256 writes). Undo writes or reconnect before continuing.");
            RecordDebug(new Dict{{"state","prepared"},{"address",address},{"before",HexBytes(before)},{"after",HexBytes(after)}});
            memoryUndo.Push(new MemoryUndo{Address=address,Before=before,After=after});
            WriteMemory(address,after); return "Verified "+after.Length+" bytes. Session undo available.";
        }
        case "undo_memory": {
            if(memoryUndo.Count==0) throw new InvalidOperationException("No memory writes to undo in this connection.");
            var entry=memoryUndo.Peek(); var current=MappedMemory(entry.Address,entry.After.Length); RequireAdvanced();
            if(!current.SequenceEqual(entry.After)) throw new InvalidOperationException("Memory changed since the write. Undo refused; inspect the journal before-image.");
            RecordDebug(new Dict{{"state","prepared"},{"address",entry.Address},{"before",HexBytes(current)},{"after",HexBytes(entry.Before)}});
            WriteMemory(entry.Address,entry.Before); memoryUndo.Pop(); return "Memory restored and verified.";
        }
        case "attach_debugger": return Change("debugger connect name=\"XbdmEV\" user=\"XbdmEV\"");
        case "detach_debugger": return Change("debugger disconnect");
        case "code_breakpoint": case "clear_code_breakpoint": {
            uint address=ArgWord(args,"address");
            if(address%4!=0) throw new ArgumentException("Code breakpoints require a 4-byte aligned address.");
            return Change("break addr=0x"+address.ToString("x8")+(name.StartsWith("clear")?" clear":""));
        }
        case "data_breakpoint": case "clear_data_breakpoint": {
            uint address=ArgWord(args,"address"); string kind=(string)args["kind"];
            if(!new[]{"read","write","readwrite"}.Contains(kind)) throw new ArgumentException("Invalid data breakpoint kind.");
            int size=(int)Number(args,"size",1,1,8);
            if((address&7)+(uint)size>8) throw new ArgumentException("Data breakpoint must fit within one 8-byte aligned block.");
            return Change("break "+kind+"=0x"+address.ToString("x8")+" size=0x"+size.ToString("x")+(name.StartsWith("clear")?" clear":""));
        }
        case "set_register": {
            uint id=ArgWord(args,"thread"); string register=((string)args["register"]).ToLowerInvariant(),value=(string)args["value"];
            if(!Regex.IsMatch(register,@"\A(?:r(?:[0-9]|[12][0-9]|3[01])|iar|lr|ctr|cr|xer|msr|fpscr|f(?:[0-9]|[12][0-9]|3[01]))\z") ||
                !Regex.IsMatch(value,@"\A(?:0x[0-9a-fA-F]{1,8}|0q[0-9a-fA-F]{1,16})\z")) throw new ArgumentException("Use a register name and 0x (32-bit) or 0q (64-bit) hexadecimal value.");
            var context=Rows("getcontext thread=0x"+id.ToString("x8")+" control int fp"); RequireAdvanced();
            if(!context.Any(s=>Regex.IsMatch(s,@"(?:^|\s)"+register+"=",RegexOptions.IgnoreCase))) throw new ArgumentException("Register not reported by this monitor.");
            RecordDebug(new Dict{{"state","prepared"},{"thread",id},{"contextBefore",context.ToArray()}});
            Change("setcontext thread=0x"+id.ToString("x8")+" "+register+"="+value);
            string updated=string.Join(" ",Rows("getcontext thread=0x"+id.ToString("x8")+" control int fp"));
            var actual=Regex.Match(updated,@"(?:^|\s)"+register+@"=(0[xq][0-9a-fA-F]+)(?:\s|$)",RegexOptions.IgnoreCase);
            if(!actual.Success || Convert.ToUInt64(actual.Groups[1].Value.Substring(2),16)!=Convert.ToUInt64(value.Substring(2),16))
                throw new IOException("Register verification failed; consult the journal's context before-image.");
            return "Register updated and verified.";
        }
        case "step_thread": {
            uint id=ArgWord(args,"thread"); string suffix=" thread=0x"+id.ToString("x8");
            Rows("isstopped"+suffix);
            var context=Rows("getcontext"+suffix+" control int fp");
            var match=Regex.Match(string.Join(" ",context),@"(?:^|\s)msr=(0x[0-9a-fA-F]{1,8})(?:\s|$)",RegexOptions.IgnoreCase);
            if(!match.Success) throw new InvalidDataException("Monitor did not return a 32-bit MSR; single-step is unavailable.");
            uint msr=DebugWord(match.Groups[1].Value);
            if(msr==uint.MaxValue) throw new InvalidOperationException("Thread context is unavailable. Halt the thread before stepping.");
            RequireAdvanced();
            RecordDebug(new Dict{{"state","prepared"},{"thread",id},{"contextBefore",context.ToArray()},{"step","MSR single-step"}});
            Change("setcontext"+suffix+" msr=0x"+(msr|0x400).ToString("x8"));
            Change("continue"+suffix); Change("go");
            return "Single-step requested. Check the event log and stop reason before the next operation.";
        }
        case "launch_title": {
            string path=Item((string)args["path"]); string directory=path.Substring(0,path.LastIndexOf('\\')+1);
            PathArgument(directory); memoryUndo.Clear();
            return Change("magicboot title=\""+path+"\" directory=\""+directory+"\"");
        }
        default: throw new ArgumentException("Unknown advanced action.");
        }
    }
}
