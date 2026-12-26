# Windows Cache Cleaner

Finds cache folders on all your fixed drives and cleans the ones you choose.

Version 1.0.0. Created by [Purple Dragon Foundation Ltd](https://www.purpledragonfoundationltd.xyz/).

## Features

- Scans every fixed drive for browser, app, game and graphics caches
- Ticks only caches known to be safe; everything else is marked **Check first** and left unticked
- Cleans everything ticked, or just one program
- Search, filters, and dark and light themes
- Always asks before deleting

## Use

1. Download `CacheCleaner.exe` and open it. It needs Windows 10 or 11, and nothing has to be installed.
2. Close your browsers and other programs. Files in use are skipped.
3. Look over the ticked rows, then press **Clean cache**.

The program is not code-signed, so Windows may show a warning the first time you open a downloaded copy.

> **Deleting is permanent.** Files do not go to the Recycle Bin. Open and check any **Check first** folder before cleaning it, because it may hold downloads or your own data.

## What it leaves alone

- Links to other folders are never followed
- Temporary files less than 24 hours old are kept
- Most of the Windows folder, installer files and program code folders are not searched

Cleaning Windows' own temporary and update files may need **Restart as administrator**.

## Build

No extra tools are needed. In PowerShell, from this folder:

```powershell
$n = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
& "$n\csc.exe" /target:winexe /optimize /win32icon:CacheCleaner.ico "/lib:$n,$n\WPF" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll /out:CacheCleaner.exe CacheCleaner.cs
```
