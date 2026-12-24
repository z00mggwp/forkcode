# ForkCode

A coding agent for Windows with its own editor: files on the left, code in the middle, chat on the right.
It works with the model you choose, in the cloud or on your own computer, and asks before it runs anything.

![ForkCode with an open file, a chat and a command waiting for approval](docs/chat.png)

[Türkçe](#türkçe)

## Get it

Download [ForkCode.exe](https://github.com/z00mggwp/forkcode/releases/latest/download/ForkCode.exe) and start it (for ARM, take the arm64 zip from [Releases](https://github.com/z00mggwp/forkcode/releases/latest)).
Nothing else to install: Windows 10 and 11 already have the WebView2 runtime it uses. The program is not signed, so Windows may show a warning the first time.

Then open a folder (`Ctrl+O`) and connect a model under **Settings > Providers**:

| | |
|---|---|
| On your computer, free | Ollama, or any OpenAI-compatible server such as LM Studio, vLLM or LiteLLM |
| With an API key | OpenRouter, OpenAI, Anthropic, Google Gemini, DeepSeek, xAI, Groq, Mistral |

## What it does

- **Reads, searches, edits and runs.** Every edit shows as a diff, with one click to undo it.
- **You decide what it may do alone.** *Ask first* asks for every edit. *Auto edits*, the default, edits files but asks before commands, deletions, the screen, mouse and keyboard. *Full auto* asks for nothing.
- **Plan mode** only reads and writes a plan. **Chat mode** uses no tools.
- **Shows the tokens.** The size of the context and the tokens of the chat are always in the status bar, and the cost when the provider reports it.
- **Its own editor**: tabs, find and replace, syntax highlighting, `Ctrl+P` for files, `Ctrl+Shift+F` for the project.
- **Terminal, chat history, eight themes**, English and Turkish.
- **Project rules** from `.forkcode/rules.md`, `AGENTS.md` or `.cursorrules`.

## Safety

- The agent's file tools stay inside the folder you opened, also through links and junctions.
- Searches skip what your `.gitignore` files exclude, in subfolders too.
- Files that usually hold secrets (`.env`, private keys) are left out of searches and are read only after you agree.
- Changing `.git` or VS Code tasks counts as running code, so it is asked.
- API keys are encrypted for your Windows account. ForkCode has no server and no telemetry: what you send goes only to the provider you picked. At startup it asks GitHub whether a newer release is out; the request says nothing about you (GitHub sees your IP address, as for any page), and you can turn it off under **Settings > General**.
- A command you approve runs with your rights, in no sandbox. Read it first, and keep *Full auto* for work you could lose.

## Build it

With the [.NET 11 SDK](https://dotnet.microsoft.com/download) on Windows:

```powershell
dotnet run --project src
dotnet test tests
```

`ForkCode.exe --demo` shows the chat with sample content and calls no model.

## Main supporter

[**Feodalix2**](https://github.com/Feodalix2), ana destekçi. Thank you.

## Türkçe

Kendi editörü olan bir kodlama agent'ı: solda dosyalar, ortada kod, sağda sohbet. İstediğin modelle çalışır (Ollama ile tamamen bilgisayarında da) ve bir şey çalıştırmadan önce sorar.

1. [ForkCode.exe](https://github.com/z00mggwp/forkcode/releases/latest/download/ForkCode.exe) dosyasını indir ve başlat.
2. `Ctrl+O` ile bir klasör aç.
3. **Ayarlar > Sağlayıcılar**'dan bir model bağla.

Agent'ın neyi sormadan yapabileceğini sohbetin üstünden seçersin: *Her şeyi sor*, *Düzenlemeler serbest* (varsayılan) ya da *Tam otomatik*. Dil Windows'tan alınır, ayarlardan değişir.

**Ana destekçi:** [Feodalix2](https://github.com/Feodalix2)

## Thanks

- [@Valoux-sec](https://github.com/Valoux-sec): accessible provider key field

## License

MIT. Contributions are welcome, see [CONTRIBUTING.md](CONTRIBUTING.md).
