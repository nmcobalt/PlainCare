# PlainCare

A small, transparent Windows health and cleanup tool. No telemetry, no third-party packages, nothing happens without your click.

It is for PCs that get slow after a few days without a restart. It shows what is using the memory, and offers a few safe actions.

> The interface is in **Greek** for now.

## Download

Get `PlainCare.exe` from the [latest release](https://github.com/nmcobalt/PlainCare/releases/latest) and double-click it. There is nothing to install. It is made for 64-bit Windows 11.

The file is not code-signed, so Windows may show "Windows protected your PC". If you downloaded it from this page, choose **More info**, then **Run anyway**. You can also build it yourself, as shown below.

## What it does

| Tab | What you get |
|---|---|
| **Υγεία** (Health) | Committed memory, available RAM, driver memory (nonpaged pool), Explorer handles and uptime, with plain-language warnings. Charts of Explorer handles and driver memory for up to 7 days. Click a memory card to see the 10 apps that use the most memory, and close or restart any of them. |
| **Ενέργειες** (Actions) | Restart Explorer, or end a heavy process group that you pick from a list. |
| **Localhost (Node)** | Every `node.exe` that listens on a port: what it is, its project, and which app started it. Open it in the browser or stop it. |
| **Καθαρισμός** (Cleanup) | Old temp files, crash dumps, error reports, Recycle Bin, and the npm and uv caches. Also opens Windows Disk Cleanup and DISM component cleanup. |
| **Startup** | Turn startup apps on or off, the same way Task Manager does. |

## Safety

- **Scan first.** Cleanup shows what it found before anything is deleted. For the file-based items you can see the file list.
- **You confirm.** Cleaning, ending processes and restarting Explorer all ask first.
- **Closes apps politely.** Closing an app is the same as pressing X, so it can ask you to save. If it stays open, PlainCare asks again before ending it by force.
- **Careful deletes.** It only deletes files inside the target folder that are older than the number of days you set. It never follows links, and it skips files in use.
- **Protected processes.** Windows processes and common security software are never offered for ending.
- **Reversible startup changes.** Startup entries are switched off, not deleted. Known security software cannot be switched off here.
- **Logged.** Every change is written to `%LOCALAPPDATA%\PlainCare\actions.log`.
- **Runs as a normal user.** Only DISM and machine-wide startup entries need administrator rights. Apps that run as administrator cannot be closed from here.

Emptying the Recycle Bin and deleting files cannot be undone.

It does not clean the registry, "boost" RAM, disable services, or change your antivirus or Windows Update.

## Privacy

The app sends nothing anywhere. It keeps its log and chart history in `%LOCALAPPDATA%\PlainCare`. The log can include the command lines of Node servers you stopped, so look through it before you share it.

## Build and run

You need Windows 11 (64-bit) and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
git clone https://github.com/nmcobalt/PlainCare.git
cd PlainCare
dotnet run --project src/PlainCare -c Release
```

To make a small `PlainCare.exe` in the `publish` folder:

```powershell
dotnet publish src/PlainCare/PlainCare.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o publish
```

That file needs the .NET 8 Desktop Runtime on the PC where it runs. To make the larger release file, which needs nothing else:

```powershell
dotnet publish src/PlainCare/PlainCare.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o release
```

## How it is built

C# and WPF on .NET 8, using only the .NET libraries and Windows APIs. There are no NuGet packages. The code is in [`src/PlainCare`](src/PlainCare), and each feature has its own file under `Services`.

The amounts of driver memory per company are estimates. The app looks for each memory tag inside the installed driver files.

## License

[MIT](LICENSE)
