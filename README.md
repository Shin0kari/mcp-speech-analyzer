# Speech Analyzer

Speech Analyzer is a Windows WinUI 3 application for Russian conversation transcription and contextual answers through Codex. It keeps the selected microphone and selected application process tree on separate channels. The Rust MCP server forwards requests to the application's local named pipe. Audio capture starts on an explicit command.

## Build from source

Use Windows x64, the .NET 10 SDK, the Windows SDK, and Rust with a linker for your Windows target.

```powershell
dotnet publish src/SpeechAnalyzer.WinUI/SpeechAnalyzer.WinUI.csproj -c Release --self-contained false
cargo build --locked --manifest-path mcp/Cargo.toml
```

Run the WinUI executable from its publish directory. Configure a local Whisper model for transcription and install and authenticate the Codex CLI with GPT-6.1 Terra access for live answers. Audio retention is off by default. The default conversation folder is Documents/Speech Analyzer/Conversations.

The source milestone is described in its GitHub Release. The [product specification](docs/product-spec.en.md) covers the wider project requirements.
