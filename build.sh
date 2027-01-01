#!/bin/bash
# Build IceBridge.exe from WSL with the C# compiler that ships with Windows.
#   ./build.sh                build IceBridge.exe (asks for admin when started)
#   ./build.sh test           build IceBridge-test.exe without the admin manifest
#   ./build.sh install [dir]  build, then copy the exe to a Windows folder
#                             (default %LOCALAPPDATA%\Programs\IceBridge)
set -e
cd "$(dirname "$0")"

CSC=/mnt/c/Windows/Microsoft.NET/Framework64/v4.0.30319/csc.exe
REFS="/win32icon:logo.ico /resource:logo.ico,logo.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.Management.dll /r:Microsoft.CSharp.dll"

if [ "$1" = "test" ]; then
    sed 's/requireAdministrator/asInvoker/' app.manifest > app-test.manifest
    "$CSC" /nologo /target:winexe /optimize+ /win32manifest:app-test.manifest $REFS /out:IceBridge-test.exe icebridge.cs
    rm -f app-test.manifest
    chmod +x IceBridge-test.exe
    echo "built IceBridge-test.exe"
    exit 0
fi

"$CSC" /nologo /target:winexe /optimize+ /win32manifest:app.manifest $REFS /out:IceBridge.exe icebridge.cs
chmod +x IceBridge.exe
echo "built IceBridge.exe"

if [ "$1" = "install" ]; then
    DEST="$2"
    if [ -z "$DEST" ]; then
        LAD=$(cd /mnt/c && cmd.exe /c "echo %LOCALAPPDATA%" 2>/dev/null | tr -d '\r')
        DEST="$(wslpath -u "$LAD")/Programs/IceBridge"
    fi
    mkdir -p "$DEST"
    cp IceBridge.exe "$DEST/"
    echo "installed to $(wslpath -w "$DEST")\\IceBridge.exe"
fi
