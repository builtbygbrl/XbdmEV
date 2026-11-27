# XbdmEV
 
A Windows desktop app for browsing files, capturing the screen and managing an Xbox 360 over your local network through its Xbox Debug Monitor (XBDM).
 
> **Use at your own risk.** The Edit tab can overwrite and delete files, change console settings and restart or shut down the console. Only connect to consoles you own or are authorized to manage, and back up anything you care about first. Edits have been tested against a simulated XBDM endpoint, not on real hardware (see [Testing status](#testing-status)).
 
## What's included
 
| File | Purpose |
| --- | --- |
| `XbdmEV.exe` | The desktop app |
| `worker.mjs`, `operations.mjs`, `edits.mjs`, `xbdm.mjs`, `diagnostics.mjs`, `screenshot.mjs` | Node scripts the app runs to talk to the console |
 
Keep all seven files together in one folder, with these exact names, and do not edit the scripts. The exe checks them against SHA-256 hashes built into it before every launch. A missing, renamed or edited script produces "Worker integrity check failed".
 
## Requirements
 
- Windows with .NET Framework 4.8
- [Node.js](https://nodejs.org/) 22.2 or later, installed in Program Files or in a trusted folder on `PATH`
- An Xbox 360 running XBDM on the same network as the PC
## Quick start
 
1. Put the seven files in a folder you trust, not Downloads or a shared writable folder.
2. Start the Xbox 360 with XBDM loaded.
3. Open `XbdmEV.exe`, enter the console's IPv4 address in **Xbox IP** and leave **Port** at `730` unless your monitor uses another port.
4. Click **Connect**. The status bar shows the connected address and **Overview** fills in.
## Using the app
 
| Tab | What it does |
| --- | --- |
| Overview | **Refresh** updates the console name, title and system information. |
| Files | Double-click a drive or folder, or type a path such as `Hdd1:\Content` and click **Open folder**. **Details** shows size, timestamps and attributes. **Preview** shows UTF-8 text, and **Next chunk** continues. **Load more** fetches the next page of entries. |
| Screen capture | **Capture screen**. If the image looks scrambled, choose **Linear** and capture again. |
| Diagnostics | Pick an inspection, fill in its arguments and click **Run inspection**. Options include drive space, network status, loaded modules, thread activity, performance counters and crash-report settings. **Read file** with base64 returns exact bytes. **Monitor help** lists the commands this build advertises. |
| Edit | Pick an **Action**, enter its arguments and click **Apply change…**. The confirmation names the target console and the change. |
 
Use the drive names your own console reports. Select a file in **Files** and click **Edit…** to open it in the text editor, or to prefill the source path when renaming a folder.
 
## Edit actions
 
| Group | Actions |
| --- | --- |
| Text | **Create or edit text** opens and saves a whole UTF-8 file up to 1 MiB. It keeps a byte-order mark and the file's LF or CRLF style, and refuses to save if the file changed since you opened it. |
| Transfers | **Upload or replace file**, **Upload multiple files** (into one existing folder) and **Write a byte range** (PC file into an existing Xbox file at a zero-based offset). |
| Files and folders | **Create folder**, **Rename or move** (full paths, same drive), **Delete file**, **Delete empty folder**, **Resize file**. Shrinking a file discards everything after the new size. |
| Attributes | Read-only and hidden flags, creation and modification times. Blank fields keep their current value. Times are ISO 8601 with a timezone, for example `2026-11-27T12:00:00Z`. |
| Console settings | **Change console name** (1 to 63 letters, digits, `_` or `-`), **Change Neighborhood color** (`black`, `blue`, `bluegray`, `nosidecar`, `white`), **Set console clock** (blank uses the PC clock). |
| Execution | **Pause title**, **Continue title**, **Suspend / Resume / Halt / Continue thread** (get thread IDs from **Diagnostics → Thread ids**), **Enable / Disable stop event**. |
| Crash reports and power | **Set crash-report mode** (`smart`, `enabled`, `disabled`), **Restart**, **Cold restart**, **Shut down**, **Eject disc tray**. After a restart or shutdown the app goes offline, so wait for XBDM to start and click **Connect**. |
 
### How file replacement works
 
Whole-file changes upload to a temporary sibling first, `ev-<token>.tmp`, keep the original as `ev-<token>.bak`, then swap the names. A failed upload never truncates the original. If something is interrupted during the swap, the app reports the recovery filenames. Inspect them before retrying.
 
If the monitor's help lists whole-file transfer but omits `writefile` or `fileeof`, **Write a byte range** and **Resize file** are done by streaming a replacement file. Leave room on the drive for the new file next to the original. A native byte-range write can leave partial data if the connection drops.
 
### Cancel and time limits
 
**Cancel** stops the current operation. Each operation has a 15-minute overall limit and each socket has an 8-second idle limit. Closing the window requests cancellation and gives the worker up to 15 seconds to clean up. After an interrupted replacement, look for leftover `ev-*.tmp` (new contents) and `ev-*.bak` (previous contents) files.
 
## Limits
 
| Item | Limit |
| --- | --- |
| Folder listing | 100 entries per page |
| Preview | 4 KiB per chunk |
| Diagnostics **Read file** | 32 KiB per read |
| Text editor | 1 MiB, UTF-8, no null bytes |
| File transfers and offsets | 32-bit, so up to 4 GiB minus one byte |
| Screenshot | 16 MiB frame |
| Xbox paths | Printable ASCII, up to 255 characters, form `Drive:\folder\file`, none of `" * ? < > |`, no `.` or `..` segments |
 
The app is Xbox 360 only and IPv4 only. It does not modify memory or registers, load executables or extensions, or send arbitrary XBDM commands.
 
## Configuration
 
`xbox.json` is optional and is not included. After a successful connection the app creates it next to the exe if the folder is writable, saving your host and port for next time. In a read-only folder, enter the address on each launch. If you share your folder, delete `xbox.json` first.
 
## Security and privacy
 
- **No telemetry, accounts or update checks.** XbdmEV connects only to the address you enter. The only file it writes on your PC is `xbox.json` (host and port).
- **XBDM is unencrypted and unauthenticated.** Commands and file contents cross the network in the clear, so use it only on a network you trust.
- **Public addresses need confirmation.** The app asks before connecting outside `10/8`, `172.16/12`, `192.168/16` and loopback `127/8`.
- **Script integrity.** The exe verifies the six scripts before each launch and holds them open read-only while a worker runs. It finds Node by full path from Program Files or `PATH`, skips its own folder, and clears `NODE_OPTIONS` and `NODE_PATH`.

## Monitor compatibility
 
In **Edit**, **Check support** reports, for each of the 26 actions, whether the monitor advertises the commands it needs, and lists advertised commands that have no app control. It compares command names only. Only trying an action shows whether its arguments and behavior work on your build.
 
### Testing status
 
- Edit actions were tested against a simulated XBDM endpoint on a PC, including interrupted uploads, path validation, cancellation and address confirmation.
- A read-only check reached a console running monitor **2.0.21076.11** and listed nine mounted drives. Its help omitted `writefile`, `fileeof` and `halt`. No edits were applied to real hardware.
## Troubleshooting
 
- **Cannot connect.** Check the Xbox dashboard for its current IP address, confirm XBDM is running and check that **Port** matches.
- **Cannot launch Node.js.** Run `node --version` in PowerShell. Install Node.js 22.2 or later in Program Files or a trusted folder on `PATH`, then reopen the app.
- **"Worker integrity check failed".** A script is missing, renamed or edited. Download the files again.
- **Public-address warning for a home console.** The console probably has a non-private address, such as an auto-assigned `169.254.x.x`. Check your router and the console's network settings.
- **File not found.** Click **Drives** in **Files** to find the mounted drive names.
## Credits
 
Built with reference to [OpenXBDM](https://github.com/landaire/openxbdm) (file and debugger operations), the [Experiment5X client](https://github.com/Experiment5X/XBDM/blob/master/Xbdm.cpp) (file management and screenshots) and the [SCSE release notes](https://www.xbins.org/nfo.php?file=xboxnfo2217.nfo) (Neighborhood color setting).
 
## Disclaimer
 
XbdmEV is an independent project and is not affiliated with or endorsed by Microsoft. Xbox and Xbox 360 are trademarks of Microsoft. The software is provided as is, without warranty. See the license for details.
 
## License
 
MIT
 
