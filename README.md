# IceBridge

IceBridge is a small Windows front end for [usbipd-win](https://github.com/dorssel/usbipd-win).
It shares USB devices with WSL 2 from one window: pick a device in the list and bind, attach,
detach or recycle it, without typing `usbipd` commands in an administrator console.

It also keeps selected devices attached by itself and recovers a port that hangs, which is what
you want when a device re-enumerates often, for example while flashing firmware.

IceBridge is one exe with no installer and no dependencies beyond Windows itself.

![The IceBridge window: the USB device list on the left, the device buttons, options and log on the right](docs/screenshot.png)

## Requirements

- Windows 10 or 11, 64-bit. The .NET Framework 4.8 that IceBridge uses is part of Windows.
- [usbipd-win](https://github.com/dorssel/usbipd-win) 5.x, installed for example with
  `winget install usbipd`.
- WSL 2 with at least one distribution. usbipd cannot attach to WSL 1.

## Run

Start `IceBridge.exe`. Windows asks for administrator rights once, because `usbipd bind` and
`usbipd unbind` need them. The **Desktop shortcut** button puts a shortcut on your desktop.

Only one IceBridge runs at a time.

The version, for example `v1.0.0`, is in the window title and on the first line of the log.
`IceBridge.exe --version` prints it without opening a window.

## The window

### USB devices

The list on the left shows every USB device usbipd knows about. It refreshes every 2 seconds, and
at once when Windows reports that a device was plugged in or removed.

| Column | Content |
| --- | --- |
| Bus | The usbipd bus id, for example `3-1`. |
| Auto | `A` when the device has **Auto keep attached** on. |
| VID:PID | USB vendor and product id. |
| Device | The product string the device reports itself, then the Windows device name, for example `Proxmark3 - USB Serial Device`. |
| Port | The serial port of the device, if it has one: the name under `/dev` in WSL while attached, for example `ttyACM0`, and the Windows COM port otherwise, for example `COM7`. |
| State | `not shared`, `shared`, `shared, forced`, `attached` or `not connected`. |

Attached devices are green and shared ones blue. **Show unplugged** also lists devices that are
shared but not plugged in, so that an old share can be removed. The round-arrow button reads the
list again at once.

### Device

The buttons act on the selected device. Hover over a button to see what it does. Right-click a
device in the list for a menu with the same actions and **Auto keep attached**.

| Button | What it does | usbipd commands |
| --- | --- | --- |
| Bind | Shares the device, so WSL is allowed to use it. | `bind` |
| Unbind | Stops sharing. The device goes back to Windows. | `unbind` |
| Attach | Connects the device to WSL. Binds it first if needed. | `bind`, `attach --wsl` |
| Detach | Disconnects the device from WSL. It stays shared. | `detach` |
| Free | Detaches and unbinds in one step. | `detach`, `unbind` |
| Reattach | Quick fix for a device that stopped answering in WSL. | `detach`, `attach --wsl` |
| Recycle | Full cycle for a port that hangs. | `unbind`, `bind`, `attach --wsl` |

The buttons sit in three columns when the window is wide enough, and in two columns otherwise.

### Options

- **Auto keep attached** switches auto mode on for the selected device. See [Auto mode](#auto-mode).
- **Force bind** binds with `--force`. Some Windows drivers and USB filters, such as UsbDk, do not
  let go of a device otherwise. IceBridge also forces the bind by itself when usbipd says it is
  required.
- **WSL distro** selects the distribution used to attach. An attached device shows up in every
  WSL 2 distribution.

### Log

The log shows every usbipd command IceBridge runs, with its output: commands in blue, warnings in
yellow, errors in red, success in green and auto mode in teal. **Wrap text** breaks long lines
instead of scrolling sideways. **Time** puts the time in front of every line; it is off by default.

## Auto mode

Auto mode is stored per VID:PID, so it also covers a device that comes back after a reboot or a
firmware flash. For a device in auto mode, IceBridge does the following:

- It attaches the device whenever the device is plugged in but not attached.
- It recycles the port (unbind, bind, attach) when a plain attach fails twice, and then tries
  again every 30 seconds.
- It checks that WSL really sees each attached device. When usbipd reports the device as attached
  but WSL does not list it on two checks in a row, at least 10 seconds apart, IceBridge recycles
  the port.

Detach, Unbind and Free switch auto mode off for the device. Otherwise the device would be
attached again at once.

Limits:

- A device that is still listed in WSL but no longer answers is not detected. Use **Reattach** or
  **Recycle**.
- With several identical devices of which only some are missing in WSL, IceBridge cannot tell
  which one hangs. It logs the situation and leaves the devices alone.
- When WSL is not running, IceBridge waits and does not recycle.

## Troubleshooting

**Attach fails with "Device in error state".** The device needs a forced bind. Tick **Force bind**
and press **Recycle**.

**Attach fails with "already attached to a client", or a device is attached again right after
Detach or Free.** Another program attaches the device, usually a console that runs
`usbipd attach --auto-attach`. IceBridge logs a warning that names those processes. Close them and
use **Auto keep attached** instead.

**A forced bind took a device away from Windows.** That is what a forced bind does: Windows cannot
use the device while it is shared. Press **Unbind** or **Free** to give it back.

**The device list stays empty and the log says usbipd.exe was not found.** Install usbipd-win and
start IceBridge again.

## Settings

IceBridge keeps its settings in `%APPDATA%\IceBridge\settings.txt`: the auto mode devices, the
options, the selected device and distribution, and the window size, position and splitter.
Delete the file to start fresh.

## Development

### Files

| File | Content |
| --- | --- |
| `icebridge.cs` | The whole program. |
| `app.manifest` | Requests administrator rights and declares DPI awareness. |
| `logo.ico` | Icon of the exe and the window. |
| `build.sh` | Build script for WSL. |
| `.github/workflows/build.yml` | GitHub Actions build, see [Continuous build](#continuous-build). |
| `docs/screenshot.png` | Screenshot used in this README. |
| `LICENSE` | GNU General Public License, version 3. |
| `AGENTS.md` | Rules for pull requests, for people and AI coding agents. |
| `CHANGELOG.md` | Notable changes per release. |

### Build

IceBridge builds with the C# compiler that is part of Windows. You do not need Visual Studio, a
.NET SDK or NuGet.

From WSL:

```
./build.sh                 # IceBridge.exe
./build.sh install [dir]   # also copy it to a Windows folder,
                           # default %LOCALAPPDATA%\Programs\IceBridge
./build.sh test            # IceBridge-test.exe, see below
```

From a Windows command prompt in the project folder:

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /optimize+ ^
  /win32manifest:app.manifest /win32icon:logo.ico /resource:logo.ico,logo.ico ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll ^
  /r:System.Management.dll /r:Microsoft.CSharp.dll /out:IceBridge.exe icebridge.cs
```

That compiler implements C# 5. Newer syntax, such as string interpolation, `?.`, `nameof`,
expression-bodied members and `out var`, does not compile.

The install step fails while IceBridge is running, because Windows locks the exe. Close IceBridge
first.

### Test build

`./build.sh test` builds `IceBridge-test.exe`. It differs from the real build in two ways:

- It does not ask for administrator rights, so it starts without a prompt. Listing devices and
  attaching work without them. Bind and unbind fail.
- It never acts on devices by itself: auto mode and its recycling are off. It reads the same
  settings file as the real build, and must not disturb devices on its own.

Set the environment variable `ICEBRIDGE_SETTINGS` to a file path to run either build with its own
settings file instead.

`IceBridge-test.exe --dump` prints the device list as IceBridge shows it, and the USB devices
that WSL sees, without opening a window.

### Version

The version is the `AssemblyVersion` line near the top of `icebridge.cs`. Change the first three
numbers for a release. The title, the log, `--version` and the file properties of the exe all
take it from there.

### Continuous build

GitHub Actions compiles `IceBridge.exe` on a Windows runner for every push to `master`, every pull
request and every tag that starts with `v`. It uses the same compiler and options as above, and a
compiler warning fails the build.

Each run keeps the exe as an artifact named after the version, for example `IceBridge-v1.0.0`.
The run summary shows the SHA-256 of the exe.

To make a release, set the version in `icebridge.cs` and push a tag with the same name, for
example `v1.0.0`. The run fails when the tag and the version differ. Otherwise it attaches
`IceBridge.exe` to the GitHub release of that tag. When there is no release yet, it creates a draft
with generated notes, which you edit and publish.

### How it works

- IceBridge runs `usbipd.exe` for every action and shows the output. It does not talk to the
  usbipd service directly, so it keeps working across usbipd-win updates.
- The device list comes from `usbipd state`, which prints JSON.
- The product string in the Device column is the `DEVPKEY_Device_BusReportedDeviceDesc` property
  of the device, read through `cfgmgr32.dll`.
- The WSL view comes from one `wsl.exe` call into a distribution that is already running.
  IceBridge never starts a distribution. The call reads three things from sysfs: the USB ids
  under `/sys/bus/usb/devices`, the `vhci_hcd` status table, which maps each WSL-side device to
  its usbipd bus id, and the tty names of those devices.
- The window is plain WinForms. The dark look is drawn by the program: buttons, check boxes,
  group boxes, list rows, the device menu and hover help are owner drawn.

## License

IceBridge is free software under the GNU General Public License, version 3 or later. See
[LICENSE](LICENSE).
