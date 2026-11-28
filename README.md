# XbdmEV

XbdmEV is a Windows desktop app and command-line client for the Xbox 360 Debug Monitor (XBDM). It lets you browse a console’s drives, download and verify files, capture screenshots, and inspect a running title. Connections start in read-only mode.

## Install on Windows

You’ll need a Windows PC with .NET Framework 4.8 and an Xbox 360 you own or administer with a compatible XBDM monitor already running. Connect both devices to a trusted network. XBDM traffic is unencrypted.

| Option | How to use it |
| --- | --- |
| Portable executable | Run `XbdmEV.exe` from a folder of your choice. The executable includes the desktop interface, command-line client, and command catalogs. |
| Per-user installer | Run `XbdmEV.msi`, then open **XbdmEV** from the Start menu. The installer places the executable in `%LOCALAPPDATA%\Programs\XbdmEV` for your Windows account. |

Both options run entirely on the PC. Node.js is only needed for development tests. The supplied 1.0.0 binaries are unsigned. To check a download, run `Get-FileHash .\XbdmEV.msi -Algorithm SHA256` in PowerShell and compare the hash with the first field in `XbdmEV.msi.sha256`. The portable executable has its own `XbdmEV.exe.sha256` file.

## Connect and download a file

1. Open XbdmEV, enter your console’s IPv4 address and XBDM port (usually `730`), and select **Connect**. **Overview** shows the console name and running title reported by the monitor.
2. Open **Files**, choose a drive, and browse to a file or folder. Use **Preview** to read text or **Hex** to inspect bytes before downloading.
3. Select one or more items, choose **Download…**, and pick a destination folder on your PC.
4. In **Transfers**, select **Start / resume**. A **Verified** result means XbdmEV checked the local file’s SHA-256 digest against a second read from the console. If a different file already occupies the destination, the transfer stops.

The desktop queue keeps partial downloads between sessions. To resume, reconnect to the same console address and port, then select **Start / resume**. **Remove selected** discards the queue entry and its partial files. Individual files must be smaller than 4 GiB.

## Desktop features

| Area | What you can do |
| --- | --- |
| Files | Browse drives, search a folder and its descendants by filename, and page through text or hex previews. |
| Screen capture | Capture the console framebuffer and save it as a PNG. Choose **Linear** if your monitor returns a linear framebuffer. |
| Diagnostics and Monitor | Inspect title, module, and thread information. Watch threads, graph performance counters, and listen for debug notifications. |
| Memory and Debugger | Inspect memory, view mapped regions, search for a byte pattern, and examine thread context. Active debugging includes breakpoints, stepping, and execution control where the monitor supports them. |
| Edit | Review supported commands with **Check support**. Uploads and other console changes require **Allow edits** and confirmation. Whole-file uploads stage and verify the replacement before renaming it. |
| Settings | Save named console profiles, discover a console by its debug name, and switch between light and dark themes. |

Advanced debugger controls require a separate **Advanced** setting for the current session. Command support varies by monitor, and module loading and unloading are unsupported. The repository includes loopback simulator tests. Physical-console validation of native edits and active debugging is still pending.

## Command line

Run these PowerShell examples from the folder containing the executable. The first command works offline. For the others, replace the example address and paths with your own.

~~~powershell
# List inspection operations and their arguments
.\XbdmEV.exe inspect catalog | Out-Host

# List the drives mounted on your console
'{}' | .\XbdmEV.exe inspect 192.168.1.20 730 xbox_list_drives | Out-Host

# Download a folder to the specified local directory
.\XbdmEV.exe download 192.168.1.20 730 'Hdd1:\Notes' 'C:\Xbox\Notes' --folder | Out-Host
~~~

`inspect` accepts a JSON object on standard input and returns JSON. For a single-file download, omit `--folder` and give the full destination filename. A CLI transfer has a 15-minute deadline. Use the desktop queue for downloads you need to resume. [Inspection command catalog](catalog.json)

## Local data

| Location | Contents |
| --- | --- |
| `xbox.json` beside the executable | Last successful console address and port, saved when the folder is writable. Omit your personal copy when publishing or sharing the project. |
| `%LOCALAPPDATA%\XbdmEV\profiles.json` | Saved console names, IPv4 addresses, and ports. |
| `%LOCALAPPDATA%\XbdmEV\downloads.json` | Desktop download queue and references to partial files. |
| `%LOCALAPPDATA%\XbdmEV\journal` | Records of requested console edits and their outcomes. |

## Build, test, and package

Run these commands in PowerShell from the repository root on Windows. The build uses the .NET Framework C# compiler and WPF assemblies. The test harness uses Node.js and local XBDM simulators.

~~~powershell
# Build the standalone executable and write its SHA-256 checksum
.\build.cmd

# Run the automated tests
node --test .\downloads.test.mjs .\smoke.test.mjs .\debug.test.mjs .\edits.test.mjs

# Exercise the desktop window against a local simulator
node .\smoke.test.mjs --window

# Create the per-user installer and verify the packaged executable
.\package.ps1
.\verify-package.ps1
~~~

The verification script compares the executable embedded in the MSI with the standalone build and checks both artifacts against their SHA-256 files.
