# Local AI Agent

A Windows chat window for an AI model that runs on your own PC. It can answer questions, read and change files, and run commands. The AI model itself runs on your PC, not in the cloud.

By default it reads files in the folder you choose without asking, and asks before it changes files or runs most commands. Choose a folder without private files in it.

**[Download the installer (0.4 MB)](../../releases/latest)**

## Contents

- [What you need](#what-you-need)
- [Install, step by step](#install-step-by-step)
- [Your first chat](#your-first-chat)
- [What each tab does](#what-each-tab-does)
- [If something goes wrong](#if-something-goes-wrong)
- [Uninstall](#uninstall)
- [What is in this repository](#what-is-in-this-repository)

## What you need

- Windows 10 (22H2) or Windows 11, 64-bit
- An NVIDIA graphics card with an up-to-date driver. Models will not start without one.
- 16 GB of RAM or more
- About 5 GB free for Ollama, plus room for the model (often 3 to 20 GB)

On a work computer, check with IT before installing.

## Install, step by step

### 1. Install Ollama

It supplies the engine that runs the model.

1. Open <https://ollama.com/download>.
2. Download `OllamaSetup.exe` and run it. Keep the normal install location.

### 2. Install Claude Code

It supplies the file and command tools.

1. Press the Windows key, type `PowerShell` and open it.
2. Paste this line and press Enter:

```powershell
irm https://claude.ai/install.ps1 | iex
```

### 3. Install Local AI Agent

1. Open the [latest release](../../releases/latest).
2. Under **Assets**, download `LocalAIAgent-v33-Small-Setup.exe`.
3. Run it and click **Install**.

Windows may show an "unknown publisher" warning because the installer is not signed. To check that your download is intact, run the line below and compare the result with the SHA-256 value on the release page.

```powershell
Get-FileHash "$env:USERPROFILE\Downloads\LocalAIAgent-v33-Small-Setup.exe"
```

### 4. Add an AI model

1. Download a chat model in GGUF format from <https://huggingface.co>. This setup was tested with a Qwen3.5 9B model in a Q4 size (about 6 GB) on a graphics card with 12 GB of memory. Other models may need extra setup.
2. Open **Import AI Model** from the desktop or Start menu.
3. Choose the `.gguf` file and click **Import model**.

Models downloaded inside the Ollama app are not used.

## Your first chat

1. Open **Local AI Agent**.
2. Type a message and send it. The first reply takes longer because the model has to load.
3. When the agent asks to change a file or run a command, read the request before you allow it.
4. When you are finished, open **Stop Local AI** to free up memory.

## What each tab does

| Tab | What it is for |
| --- | --- |
| Chat | Talk to the model, attach files and approve actions |
| Models | Switch models, or set a backup model to try when one fails |
| Importer | Add a downloaded `.gguf` model |
| Permissions | Choose which folders the agent may use |
| Handoffs | Pass a task to Codex, Claude or Gemini and bring the answer back |
| Tools | Open the project folder, PowerShell, Command Prompt or a file editor |
| Connect | Use the chat from a phone, or run the model on a second PC |

## If something goes wrong

| Problem | What to try |
| --- | --- |
| The model does not start | Check that the PC has an NVIDIA card with a current driver, and that Ollama is installed. If you installed Ollama somewhere else, run the Local AI Agent setup again. |
| "No model imported yet" | Import a `.gguf` file (step 4) |
| "Port 11435 is already in use" | Another program is using that port. Close it, or restart the PC. |
| The file-agent client is not installed | Install Claude Code (step 2) |
| The import says the model is too large | Download a smaller model, or a smaller size of the same one |
| Anything else | Look in the `logs` folder where Local AI Agent is installed |

## Uninstall

Open **Settings > Apps > Local AI Agent > Uninstall**. You can keep your models and chats. Ollama and Claude Code are removed separately.

## What is in this repository

| Folder | What is in it |
| --- | --- |
| `launcher/Chat` | The app, written in C# |
| `launcher` | PowerShell scripts that start, stop, import and switch models |
| `launcher/PC-Link` | Tools for running the model on a second PC |
| `launcher/web` | The browser chat page and the phone page |
| `launcher/Templates` | Chat formats for certain Qwen models |
| `installer-build` | The setup program and the script that builds it |

To build the app from source on Windows:

```powershell
powershell -ExecutionPolicy Bypass -File .\launcher\Build-LocalChat.ps1 -OutputPath ".\Local AI Agent v33.exe"
```

This is version 33. It was tested on one Windows 10 PC with an RTX 3080 Ti.
