@echo off
chcp 65001 >nul
echo Starting StellarNet 2.0 Pure C# (.NET 8) Console Server...
dotnet run --project "%~dp0ServerHost\StellarNet.ServerHost.csproj" -- %*
pause
