<h1 align="center"><img src=".github/assets/4Open-README.png" alt="4Open" width="100%"></h1>

<p align="center">
  <strong>Community development of the 4Story client and servers</strong><br>
  <a href="README.md">Čeština</a> · <strong>English</strong>
</p>

<p align="center">
  <a href="INSTALLATION.en.md">Installation</a> ·
  <a href="#architecture">Architecture</a> ·
  <a href="#development-and-testing">Development and testing</a> ·
  <a href="PATCHNOTES.en.md">Release notes</a>
</p>

**4Open is an independently developed community implementation of 4Story. We are gradually replacing the original technology stack with our own architecture, modern technologies and newly written source code.**

Our long-term goal is to create a secure, transparent and fully independent implementation that everyone can use free of charge. We want to preserve the original gameplay while giving players and developers the freedom to run, customize and expand their own game worlds.

We publish the source code and change history so anyone can inspect what they run on their computer. We aim to provide a client and server files free of malicious code and to reduce scams involving the sale of server files from unverified sources.

The project includes a C++ client, five .NET 10 servers and tools for managing the game.

> [!IMPORTANT]
> **4Open is in development.** To run the game locally, you need your own copies of `TGLOBAL_RAGEZONE.bak` and `TGAME_RAGEZONE.bak`. The repository does not include these database backups. You can [build the servers](#development-and-testing) and work on the code without them.

## Getting started

| I want to… | First step |
|---|---|
| Run the game on my PC | Follow the [installation guide](INSTALLATION.en.md) from Git LFS setup to your first login. |
| Change graphics or controls | Read the [client build guide](Client/BUILD-CMAKE.md) and [graphics settings](PATCHNOTES.en.md#grafika-482). |
| Fix a gameplay issue | Start with the [Map server](Servers/TMapSvr.Net/README.md) and check the expected behavior against the [Gameforge references](Gameforge/). |
| Manage a local server | See the [Happy console guide](Tools/Happy.Rust/README.md). |
| Develop 4OpenAdmin and 4OpenOrchestrator | See [local setup, tests and roadmap](Tools/4OpenAdmin/docs/README.md) (Czech). |

## Development status

**We now develop 4Open as our own version of 4Story on a separate release line.** Development continues independently of the original 4Dev project. We track client and server changes in the [4Open release notes](PATCHNOTES.en.md).

We use Gameforge’s Czech edition of 4Story 5.0.1 as a [reference for game content](Gameforge/target.json). 4Open follows its own version numbering.

- **Available today** — an SDL3 and bgfx client with build instructions for [Windows](INSTALLATION.en.md#windows) and [Linux](INSTALLATION.en.md#linux), five server applications and [database migrations](Database/migrations/README.md).
- **Verification in progress** covers quest progression, consistency between game data and the client, and persistence across logout and restart.
- **Remaining .NET work** includes running BoW and BR matches and receiving logs over UDP.

[Detailed gameplay verification status](Gameforge/baseline-readiness.json) · [.NET port inventory](Gameforge/dotnet-port.json)

## Architecture

For local play, the client runs directly on your computer. [Docker Compose](docker-compose.yml) runs the five servers, SQL Server, the database importer and Mailpit for testing email.

```mermaid
flowchart LR
    L["Launcher"] --> P[Patch]
    C["Game client"] --> A[Login]
    C --> M[Map]
    M <--> W[World]
    H["Happy console"] --> T[Control]
```

| Service | Responsibilities |
|---|---|
| [Patch](Servers/TPatchSvr.Net/README.md) | Client versions and available updates |
| [Login](Servers/TLoginSvr.Net/README.md) | Authentication, character creation and selection |
| [Map](Servers/TMapSvr.Net/README.md) | Movement, combat, quests and interactions on each map |
| [World](Servers/TWorldSvr.Net/README.md) | Coordination across maps and world events |
| [4OpenOrchestrator](Servers/4OpenOrchestrator/README.md) | Server monitoring and administrative commands |

## Development and testing

To build the servers, install the **.NET 10 SDK**. After cloning the repository, run these commands from its root directory.

```powershell
dotnet build Servers/Servers.Net.slnx -c Release
dotnet test Servers/Servers.Net.slnx -c Release
```

SQL-backed tests require additional setup. See the relevant service guide above. For gameplay changes, also verify the behavior in the game client.

<details>
<summary>Where can I find the source files?</summary>

- [Client/](Client/) — C++ client and build scripts.
- [Game/](Game/) — game data, [configuration](Game/config.ini) and the destination for the built client.
- [Servers/](Servers/) — active implementations in `*.Net` directories and the original C++ servers for comparison.
- [Database/](Database/) — database initialization and migrations.
- [Lib/](Lib/) — engine, UI, networking and third-party libraries.
- [Tools/](Tools/) — launcher, editors and tools for managing and verifying data.
- [Gameforge/](Gameforge/) — reference material for comparing game content and verification results.

</details>

## Origins and licensing

4Open grew out of the [4Dev fork](https://github.com/t-vanek/4Dev) of [Pi-Bouf/4Dev](https://github.com/Pi-Bouf/4Dev). Thanks to Zemi, Araz and everyone who has contributed so far.

The repository does not yet have a project-wide license. Check the permissions for each component before reusing or redistributing code, game data or artwork.
