# Standalone .NET 8 Headless Server & Zero-Disconnect ALC Hotfix Guide

## Running the Pure C# Console Server
```bash
dotnet run --project Packages/com.starrdream.stellarnet/ServerTemplate~/ServerHost/StellarNet.ServerHost.csproj -- --transport kcp --db inmemory
```
Flags:
- `--transport kcp|tcp`
- `--db inmemory|mysql|mongodb`
- `--port 7777` (Core) · `--lockstep-port 7780` · `--hybrid-port 7785` · `--http-port 18080` · `--admin-port 18090`

## Exporting Production Server & Pushing Zero-Disconnect Hotfix
1. Call MCP `stellarnet_export_server(outputDir="ServerBuild")`.
2. Build business logic hotfix assembly: `dotnet build ServerBuild/ServerHotfix/StellarNet.ServerHotfix.csproj -c Release`.
3. Push live hotfix without disconnecting any online client:
   - Via MCP: `stellarnet_console_server_control(action="hotfix", dllPath=".../StellarNet.ServerHotfix.dll")`
   - Or HTTP: `POST http://127.0.0.1:18090/admin/hotfix` with `{"dllPath":"..."}`
4. Verify old `AssemblyLoadContext` GC-unloaded cleanly via `GET http://127.0.0.1:18090/admin/status` (`previousAlcCollected: true`).

## Atomic Config Hot-Reload
Edit `Config/netconfig.json` and trigger `POST http://127.0.0.1:18090/admin/reload-config` (or file watcher auto-reloads). Invalid JSON or out-of-range values are rejected atomically, keeping the previous healthy config snapshot active.
