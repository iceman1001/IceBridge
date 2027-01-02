# Change Log
All notable changes to this project will be documented in this file.
This project uses the changelog in accordance with [keepchangelog](http://keepachangelog.com/). Please use this to write notable changes, which is not the same as git commit log...

## [unreleased][unreleased]
- Added `CHANGELOG.md` (@iceman1001)

## [v1.0.1][2027-01-02]
- Added device list right-click menu - Attach, Detach, Reattach, Bind, Unbind, Free, Recycle and Auto keep attached, each with the hover help of its button (@iceman1001)
- Fixed device list - a double click on a column divider fits the column to its header and its cells (@iceman1001)
- Changed continuous build - a tag build attaches `IceBridge.exe` to the GitHub release of the tag (@iceman1001)

## [v1.0.0][2027-01-01]
- Added IceBridge - a Windows GUI for usbipd-win, one exe that runs `usbipd.exe` for every action (@iceman1001)
- Added device list from `usbipd state` - bus id, auto mark, VID:PID, product name, serial port in WSL or Windows, state (@iceman1001)
- Added Bind, Unbind, Attach, Detach, Free, Reattach and Recycle buttons, with hover help that names the usbipd commands (@iceman1001)
- Added Auto keep attached - attaches a device again after a flash or a reboot, and recycles its port when it hangs (@iceman1001)
- Added Force bind, Show unplugged, WSL distro choice and a desktop shortcut (@iceman1001)
- Added log with coloured lines, optional time stamps and line wrap (@iceman1001)
- Added device list refresh at once when Windows reports a device change (@iceman1001)
- Added version in the title, the log and `--version` (@iceman1001)
- Added GitHub Actions build - keeps `IceBridge.exe` as an artifact of every run (@iceman1001)
