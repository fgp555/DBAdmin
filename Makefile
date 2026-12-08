.DEFAULT_GOAL := build

.PHONY: build open
build:
	dotnet publish DBAdmin/DBAdmin.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true

open:
	powershell.exe -NoProfile -Command "Invoke-Item -LiteralPath 'DBAdmin/bin/Release/net10.0-windows/win-x64/publish'"
