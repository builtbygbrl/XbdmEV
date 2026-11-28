using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// A single caller owns a connection. A fresh connection may replay a read if
// a monitor closes the previous socket between requests.
internal sealed partial class DownloadClient : IDisposable
{
    readonly IPAddress host;
    readonly int port;
    CancellationToken cancel;
    TcpClient socket;
    BufferedStream input;
    CancellationTokenRegistration registration;
    string greeting;
    internal Action StageChanged;

    internal void SetCancellation(CancellationToken token)
    {
        registration.Dispose();
        cancel = token;
        if (socket != null) registration = token.Register(socket.Close);
    }

    internal DownloadClient(IPAddress host, int port, CancellationToken cancel)
    {
        this.host = host; this.port = port; this.cancel = cancel;
    }
    internal static bool IsLocal(IPAddress host)
    {
        var b = host.GetAddressBytes();
        return b.Length == 4 && (b[0] == 127 || b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168));
    }
    public void Dispose()
    {
        ResetDebugSession();
        registration.Dispose();
        if (socket != null) socket.Close();
        socket = null; input = null;
    }
    void Open()
    {
        var connection = new TcpClient(AddressFamily.InterNetwork) { ReceiveTimeout = 8000, SendTimeout = 8000, NoDelay = true };
        socket = connection;
        registration = cancel.Register(connection.Close);
        var connecting = connection.BeginConnect(host, port, null, null);
        using (var handle = connecting.AsyncWaitHandle) {
            if (!handle.WaitOne(8000)) throw new IOException("XBDM connection timed out.");
            connection.EndConnect(connecting);
        }
        input = new BufferedStream(connection.GetStream(), 65536);
        var banner = Line();
        Expect(banner, 201); greeting = banner.Substring(4).Trim();
    }
    string Line()
    {
        var text = new StringBuilder();
        while (text.Length <= 65536) {
            int b = input.ReadByte();
            if (b < 0) throw new EndOfStreamException("XBDM disconnected.");
            if (b == 10) return text.ToString().TrimEnd('\r');
            text.Append((char)b);
        }
        throw new InvalidDataException("Oversized XBDM reply.");
    }
    static void Expect(string line, int code)
    {
        if (!Regex.IsMatch(line, "^" + code + "[- ]")) throw new InvalidDataException("XBDM replied " + line);
    }
    T Request<T>(string command, Func<string,T> read, bool replay = true, bool requireAdvanced = false)
    {
        if (command.Any(c => c < 32 || c > 126)) throw new ArgumentException("Invalid command characters.");
        CheckConnection();
        if(requireAdvanced && (!advanced || socket==null)) throw new InvalidOperationException("Connection changed. Enable Advanced again before editing.");
        bool reusable = replay && socket != null;
        for (;;) {
            cancel.ThrowIfCancellationRequested();
            try {
                if (socket == null) Open();
                var bytes = Encoding.ASCII.GetBytes(command + "\r\n");
                socket.GetStream().Write(bytes,0,bytes.Length);
                return read(Line());
            } catch (Exception e) {
                Dispose();
                cancel.ThrowIfCancellationRequested();
                if (!reusable || (!(e is IOException) && !(e is SocketException))) throw;
                reusable = false;
            }
        }
    }
    void CheckConnection()
    {
        cancel.ThrowIfCancellationRequested();
        if (socket==null) return;
        try {
            if (socket.Client==null || (socket.Client.Poll(0,SelectMode.SelectRead) && socket.Available==0)) Dispose();
        } catch (ObjectDisposedException) { Dispose(); }
          catch (SocketException) { Dispose(); }
        cancel.ThrowIfCancellationRequested();
    }
    internal static string PathArgument(string path)
    {
        path = path.Replace('/','\\');
        if (path.Split('\\').Any(s=>s=="." || s=="..")) throw new ArgumentException("Use an absolute Xbox path without dot segments.");
        if (path.Length > 255 || !Regex.IsMatch(path, @"\A[A-Za-z0-9_-]+:(?:\\[^:]*)?\z") ||
            path.Any(c => c < 32 || c > 126 || "\"*?<>|".Contains(c))) throw new ArgumentException("Invalid absolute Xbox path.");
        if (path.EndsWith(":")) path+="\\";
        return " name=\"" + path + "\"";
    }
    internal List<string> Rows(string command)
    {
        return Request(command, status => {
            if (status.StartsWith("200-") || status.StartsWith("200 ")) return new List<string> { status.Substring(4).Trim() };
            Expect(status,202);
            var rows = new List<string>();
            int size = 0;
            for (;;) {
                string line = Line();
                if (line == ".") return rows;
                size += line.Length + 1;
                if (size > 4194304 || rows.Count >= 65536) throw new InvalidDataException("XBDM listing exceeded its limit.");
                rows.Add(line);
            }
        });
    }
    static uint SizeWord(string text, string name, bool required)
    {
        var match = Regex.Match(text, @"(?:^|\s)" + name + @"=(0x[\da-fA-F]+|\d+)(?=\s|$)", RegexOptions.IgnoreCase);
        if (!match.Success) { if (!required) return 0; throw new InvalidDataException("Missing file size."); }
        string value = match.Groups[1].Value;
        return Convert.ToUInt32(value, value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 16 : 10);
    }
    long Size(string path)
    {
        string row = string.Join(" ", Rows("getfileattributes" + PathArgument(path)));
        if (SizeWord(row,"sizehi",false) > 0) throw new InvalidDataException("The monitor's ranged read supports files smaller than 4 GiB.");
        return SizeWord(row,"sizelo",true);
    }
    void Exact(byte[] data, int count)
    {
        int offset = 0;
        while (offset < count) {
            int got = input.Read(data,offset,count - offset);
            if (got == 0) throw new EndOfStreamException("Incomplete file data.");
            offset += got;
        }
    }
    void Chunk(string path, long offset, byte[] data, int count)
    {
        Request("getfile" + PathArgument(path) + " offset=0x" + offset.ToString("x") + " size=0x" + count.ToString("x"), status => {
            Expect(status,203);
            var prefix = new byte[4]; Exact(prefix,4);
            if (BitConverter.ToUInt32(prefix,0) != count) {
                Array.Reverse(prefix);
                if (BitConverter.ToUInt32(prefix,0) != count) throw new InvalidDataException("Unexpected file block length.");
            }
            Exact(data,count); return true;
        });
    }
    static void CheckLocal(string path)
    {
        for (var item = new FileInfo(Path.GetFullPath(path)); item != null; ) {
            try {
                if ((File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Choose a destination without links or junctions: " + item.FullName);
            } catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
            var parent = Directory.GetParent(item.FullName);
            item = parent == null ? null : new FileInfo(parent.FullName);
        }
    }
    internal static void CheckStage(string destination,string stage)
    {
        if (string.IsNullOrEmpty(stage) || !string.Equals(Path.GetDirectoryName(Path.GetFullPath(destination)),
            Path.GetDirectoryName(Path.GetFullPath(stage)),StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(Path.GetFileName(stage),@"\A\.xb-[a-f0-9]{32}\.part\z",RegexOptions.CultureInvariant))
            throw new InvalidDataException("Invalid partial download path.");
        CheckLocal(stage);
    }
    [StructLayout(LayoutKind.Sequential)]
    struct FileIdentity
    {
        public uint attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME created,accessed,modified;
        public uint volume,sizeHi,sizeLo,links,indexHi,indexLo;
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle,out FileIdentity identity);
    internal static string LocalName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.EndsWith(".") || name.EndsWith(" ") || name.Any(c => c < 32 || c > 126) ||
            Regex.IsMatch(name, @"^(?:con|prn|aux|nul|conin\$|conout\$|com[0-9]|lpt[0-9])(?: *\.|$)",RegexOptions.IgnoreCase))
            throw new InvalidDataException("Unrepresentable Windows filename: " + name);
        return name;
    }
    // The caller owns the randomly named staged files for the lifetime of a queue entry.
    internal string Download(string remote, string target, bool directory, bool overwrite,
        Dictionary<string,string> partials, Action<string,long,long> progress)
    {
        PathArgument(remote);
        target = Path.GetFullPath(target);
        CheckLocal(target);
        if (!directory) return CopyFile(remote,target,overwrite,partials,progress);
        Directory.CreateDirectory(target);
        var pending = new Stack<KeyValuePair<string,string>>();
        pending.Push(new KeyValuePair<string,string>(remote,target));
        int files = 0;
        while (pending.Count > 0) {
            var folder = pending.Pop();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in Rows("dirlist" + PathArgument(folder.Key))) {
                var match = Regex.Match(row, @"(?:^|\s)name=(?:""([^""]+)""|([^\s""]+))(?=\s|$)",RegexOptions.IgnoreCase);
                if (!match.Success) throw new InvalidDataException("Unrecognized directory entry.");
                string name = LocalName(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value);
                if (!seen.Add(name)) throw new InvalidDataException("Duplicate Windows filename: " + name);
                string local = Path.Combine(folder.Value,name), source = folder.Key.TrimEnd('\\','/') + "\\" + name;
                PathArgument(source); CheckLocal(local);
                if (Regex.IsMatch(Regex.Replace(row,@"""[^""]*""",""),@"(?:^|\s)directory(?:\s|$)",RegexOptions.IgnoreCase)) {
                    Directory.CreateDirectory(local); pending.Push(new KeyValuePair<string,string>(source,local));
                } else { CopyFile(source,local,false,partials,progress); files++; }
            }
        }
        return files + " verified files";
    }
    string CopyFile(string remote, string target, bool overwrite, Dictionary<string,string> partials, Action<string,long,long> progress)
    {
        long size = Size(remote);
        string stage;
        bool existing = File.Exists(target) && !overwrite;
        if (existing) stage = target;
        else if (!partials.TryGetValue(target,out stage) || !File.Exists(stage)) {
            stage = Path.Combine(Path.GetDirectoryName(target), ".xb-" + Guid.NewGuid().ToString("N") + ".part");
            using (new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None)) { }
            partials[target]=stage;
            if (StageChanged!=null) StageChanged();
        }
        if (existing) CheckLocal(stage); else CheckStage(target,stage);
        var data = new byte[32768];
        using (var file = new FileStream(stage,FileMode.Open,existing ? FileAccess.Read : FileAccess.ReadWrite,FileShare.Read))
        using (var expected = SHA256.Create())
        using (var actual = SHA256.Create()) {
            if (!existing) {
                FileIdentity identity;
                if (!GetFileInformationByHandle(file.SafeFileHandle,out identity) || identity.links!=1) throw new IOException("Partial download must be an ordinary unshared file.");
            }
            if (file.Length > size || (existing && file.Length != size)) throw new IOException("Different file already present: " + stage);
            long resume = file.Length;
            file.Position = resume;
            for (long pos = resume; pos < size;) {
                int count = (int)Math.Min(data.Length,size - pos);
                Chunk(remote,pos,data,count); file.Write(data,0,count);
                pos += count; progress(remote,pos,size);
            }
            if (!existing) file.Flush(true);
            for (long pos = 0; pos < size;) {
                int count = (int)Math.Min(data.Length,size-pos);
                Chunk(remote,pos,data,count);
                expected.TransformBlock(data,0,count,data,0);
                pos += count; progress("Verify " + remote,pos,size);
            }
            expected.TransformFinalBlock(new byte[0],0,0);
            file.Position = 0;
            for (int n; (n=file.Read(data,0,data.Length)) > 0;) {
                cancel.ThrowIfCancellationRequested();
                actual.TransformBlock(data,0,n,data,0);
            }
            actual.TransformFinalBlock(new byte[0],0,0);
            if (!actual.Hash.SequenceEqual(expected.Hash) || Size(remote) != size) {
                if (!existing) file.SetLength(0);
                throw new InvalidDataException("Verification failed for " + remote + ". Check the source and retry.");
            }
            cancel.ThrowIfCancellationRequested();
            if (existing) return BitConverter.ToString(actual.Hash).Replace("-","");
        }
        if (File.Exists(target) && overwrite) File.Replace(stage,target,null);
        else File.Move(stage,target);
        partials.Remove(target);
        if (StageChanged!=null) StageChanged();
        return "Verified " + remote;
    }
}
