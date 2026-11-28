# XbdmEV (Xbox_Debug_Monitor_Evaluation)

XbdmEV is a Windows app for managing an Xbox 360 running the Xbox Debug Monitor (XBDM). Browse the console’s drives, download and verify files, capture screenshots, and inspect a running title. Each connection starts in read-only mode.

Build the standalone EXE from this source, or use a separately distributed Windows installer.

## Install and connect

1. Use a Windows PC with .NET Framework 4.8 and an Xbox 360 you own or administer. The console must already have a compatible XBDM monitor running.
2. Download and run `XbdmEV.msi` on the PC. It installs the app for your Windows account and adds **XbdmEV** to the Start menu.
3. Open **XbdmEV**, enter the console’s IPv4 address and XBDM port (usually `730`), and select **Connect**. In **Overview**, check the console name and running title.

Use a trusted local network. XBDM sends files and console commands without encryption or authentication.

## Download your first file

1. Open **Files**, choose a drive, and browse to a file or folder. You can inspect a file first with **Preview** or **Hex**.
2. Select the items you want, choose **Download…**, and pick a destination folder on your PC.
3. In **Transfers**, select **Start / resume**. A **Verified** result means the local file’s SHA-256 hash matched a second read from the console.

If a download is interrupted, reconnect to the same console address and port, then select **Start / resume** again. The queue survives closing the app. If a different file already exists at the destination, XbdmEV stops the transfer and preserves the existing file.

## Other features

| Area | What you can do |
| --- | --- |
| Files | Search a folder and its subfolders by filename. Read text or inspect bytes in a hex view. |
| Screen capture | Capture the current frame and save it as a PNG. |
| Diagnostics and Monitor | Inspect modules and threads, graph performance counters, and watch debug events. |
| Memory and Debugger | Read memory, search for byte patterns, and inspect thread context. Breakpoints and stepping depend on monitor support. |
| Edit | Review the commands your monitor supports and upload files. Desktop edits require **Allow edits** and confirmation. |
| Settings | Save named console profiles or find a console on your network by its debug name. |

Native edits and active debugging have been tested against a simulator. Validation on physical Xbox 360 hardware is still pending for those features.

## Verify the installer

The v1.0.0 installer is unsigned. To check that your download matches the published release, open PowerShell in the folder containing the MSI and run the following command.

```powershell
Get-FileHash .\XbdmEV.msi -Algorithm SHA256
```

The expected SHA-256 for **XbdmEV.msi v1.0.0** appears below.

```text
d1cdcdba0aa7faabd67a9e3a39a0329767e990ae888a4374af4242efe548186c
```


## Build from source

On Windows with the .NET Framework 4.8 compiler available, run:

```powershell
.\build.cmd
```

The output is `XbdmEV.exe`. No Node installation is needed to build or run the app.
For the automated loopback tests only, install Node.js 22.2 or newer and run:

```powershell
node --test .\debug.test.mjs .\downloads.test.mjs .\smoke.test.mjs
node .\smoke.test.mjs --window
```

To package and verify the unsigned installer:

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\package.ps1
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\verify-package.ps1
```

Saved console configuration is intentionally absent. The initial address is blank.
This archive contains source and test fixtures, without build output, journals,
console data, repository history, or personal release-account links. Example IPs
in tests and UI hints are loopback, documentation, or generic private-network addresses.

Module loading and unloading remain unimplemented. Active debugging still requires
validation against physical console hardware; simulator tests do not establish it.
