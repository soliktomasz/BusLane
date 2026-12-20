# BusLane

A cross-platform Azure Service Bus management tool built with Avalonia UI and .NET 11.

![.NET 11](https://img.shields.io/badge/.NET-11.0-512BD4?style=flat&logo=dotnet)
![Avalonia UI](https://img.shields.io/badge/Avalonia-12.2-8B44AC?style=flat)
![License](https://img.shields.io/badge/License-MIT-green.svg)
![Platform](https://img.shields.io/badge/Platform-macOS%20%7C%20Windows%20%7C%20Linux-lightgrey.svg)
[![Ask DeepWiki](https://deepwiki.com/badge.svg)](https://deepwiki.com/soliktomasz/BusLane)
[![BuyMeACoffee](https://img.shields.io/badge/Buy%20Me%20A%20Coffee-tomaszsolik-FFDD00?style=flat&logo=buy-me-a-coffee&logoColor=000000)](https://www.buymeacoffee.com/tomaszsolik)
[![ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/T6T51SJG3D)

<p align="center">
  <a href="https://soliktomasz.github.io/BusLane/">Website</a> |
  <a href="#installation">Installation</a> |
  <a href="#features">Features</a> |
  <a href="SECURITY.md">Security</a> |
  <a href="https://deepwiki.com/soliktomasz/BusLane">Documentation</a>
</p>

---

![BusLane Main Screen](docs/pics/MainWindow.png)

## Features

- **Dual connection modes** - Azure Identity authentication or direct connection strings
- **Full entity support** - Queues, topics, subscriptions, and session-enabled entities
- **Message operations** - Peek, receive-lock settlement, deferred receive, send/schedule, resend from DLQ, purge, search and filter
- **Scheduled-message console** - Search, clone, cancel, reschedule, refresh, and locally resolve messages scheduled through BusLane
- **Namespace topology tools** - Export, dry-run compare, and non-destructive import/clone of queues, topics, subscriptions, and rules
- **Live monitoring** - Real-time message streaming, charts, and configurable alerts
- **Secure storage** - AES-256 encrypted connection strings with a random per-user key
- **MCP server** - Let AI assistants (Claude, VS Code, Cursor, Codex and others) work with Service Bus through `buslane-mcp`, with read-only or safe-write permission modes and ready-to-paste client configs
- **Optional app lock** - Launch-time password gate with recovery code support and optional Touch ID or Windows Hello unlock shortcuts when supported

## Installation

Download the latest release from [Releases](https://github.com/soliktomasz/BusLane/releases).

**macOS note:** Run `xattr -cr "/Applications/BusLane.app"` if Gatekeeper blocks the app.

### Build from Source

```bash
git clone https://github.com/soliktomasz/BusLane.git
cd BusLane
dotnet build
dotnet run --project BusLane
```

## Prerequisites

- [.NET 11.0 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) (for building)
- Azure RBAC roles: `Azure Service Bus Data Receiver`, `Azure Service Bus Data Sender`, `Reader`

## Usage

**Azure mode:** Sign in with Azure > Select subscription > Browse namespaces > View messages

**Connection string mode:** Open connection library > Add/select connection > Browse entities

**App lock:** Open Settings > Security > Enable App Lock > Save the one-time recovery code somewhere safe

## Contributing

Contributions welcome. Fork, create a feature branch, and submit a PR.

## License

MIT - see [LICENSE](LICENSE)
