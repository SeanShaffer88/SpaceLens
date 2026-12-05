# SpaceLens

Disk space treemap + duplicate finder. Fast scan in background, visual treemap, safe delete to Recycle Bin with a report.

Modern WPF (.NET 8) Windows 11 app with a dark UI.

## Features

- Background (non-blocking) disk scanning with cancellation
- Interactive treemap visualization of folder sizes (click a tile to list its files)
- Duplicate file finder (SHA-256 hash)
- Safe delete → Recycle Bin (recoverable) + deletion report

## Requirements

- Windows 11
- .NET 8 SDK

## Run

```bash
dotnet run
```

Or open the folder in Visual Studio / VS Code and press F5.

## How it works

1. Pick a fixed drive and click **Scan** — the drive is walked on a background task (`Task.Run`) so the UI stays responsive; **Cancel** aborts.
2. The folder tree is laid out as a treemap on a `Canvas`. Clicking a tile shows the largest files in that folder.
3. **Find Duplicates** hashes every scanned file with SHA-256 and groups identical files.
4. Selecting files and clicking **Delete Selected → Recycle Bin** moves them to the Recycle Bin via `Microsoft.VisualBasic.FileIO` (no permanent delete) and writes a deletion report in the footer.
