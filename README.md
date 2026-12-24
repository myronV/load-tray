# LoadTray

A Windows tray icon that shows what is loading your PC: which project, which container, which process.
Made for working with AI agents, when tests and builds run side by side in WSL2 and Docker.

![The LoadTray panel](screenshot.png)

The interface is in Ukrainian.

## What it shows

- CPU and RAM of the whole PC, with WSL2 and its file cache listed separately.
- Load by project: git repository, worktree, containers, processes and the running script (`pnpm test` and the like).
- Claude and Codex plan limits, and the time until they reset.

Hover over the icon for a short summary, click it to open the panel, right-click for autostart and exit.
Icon colour: grey means quiet, green means your projects are working, yellow and red mean the PC is under heavy load.

## Installation

You need 64-bit Windows 11. There is nothing to install: the build uses the C# compiler that ships with Windows.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

This creates `LoadTray.exe`. Put it in a permanent folder, run it, and turn on autostart from the right-click menu if you want it.
Windows 11 hides new icons behind the `^` arrow at first; drag the icon from there to the taskbar.

## Where the data comes from

| What | Source | How the project is found |
|---|---|---|
| Windows processes | a Windows system call | `-projectPath` for Unity, paths in the command line, the parent process |
| WSL2 processes | `collector.py` reads `/proc` | working folder → git repository |
| Containers | Docker API | the path in the Docker Compose labels |
| Claude limits | the `/usage` command of Claude Code in WSL2, every 10 minutes | – |
| Codex limits | Codex session logs on this PC | – |

The program does not read passwords or tokens, sends nothing anywhere itself, and does not wake WSL2 when it is off.
WSL2 needs `python3`; the Claude limits also need Claude Code installed there and signed in.

## Limitations

- Docker image builds and very short processes are counted under "WSL2: система, Docker, короткі процеси" (WSL2: system, Docker, short processes).
- The Claude limit updates only while WSL2 is running, the Codex limit only when Codex is used on this PC.
- Unity project detection has only been tested with a stand-in process.

## Checking it

`LoadTray.exe --check panel.png` prints a sample as text and saves a picture of the panel.
