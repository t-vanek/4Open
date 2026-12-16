<h1 align="center"><img src=".github/assets/4Open-README.png" alt="4Open" width="100%"></h1>

<p align="center">
  <strong>Komunitní vývoj klienta a serverů pro 4Story</strong><br>
  <strong>Čeština</strong> · <a href="README.en.md">English</a>
</p>

<p align="center">
  <a href="INSTALLATION.md">Instalace</a> ·
  <a href="#architektura">Architektura</a> ·
  <a href="#vývoj-a-testy">Vývoj a testy</a> ·
  <a href="PATCHNOTES.md">Přehled změn</a>
</p>

**4Open je nezávisle vyvíjená komunitní implementace 4Story, která postupně nahrazuje původní technologický základ vlastní architekturou, moderními technologiemi a nově vytvořeným zdrojovým kódem.**

Naším dlouhodobým cílem je vytvořit bezpečnou, transparentní, bezplatně dostupnou a plně samostatnou implementaci. Chceme zachovat původní herní zážitek a umožnit hráčům i vývojářům provozovat, upravovat a dále rozvíjet vlastní herní svět.

Zveřejňujeme zdrojový kód i historii změn, aby si každý mohl ověřit, co spouští na svém počítači. Chceme všem nabídnout klienta a serverové soubory bez škodlivého kódu a omezit podvodný prodej serverových souborů z neověřených zdrojů.

Projekt zahrnuje klienta v C++, pět serverů v .NET 10 a nástroje pro správu hry.

> [!IMPORTANT]
> **Projekt je ve vývoji.** Pro místní spuštění potřebujete vlastní zálohy `TGLOBAL_RAGEZONE.bak` a `TGAME_RAGEZONE.bak`. Repozitář je neobsahuje. Bez nich můžete [sestavit servery](#vývoj-a-testy) a pracovat na kódu.

## Kde začít

| Chci… | První krok |
|---|---|
| Spustit hru na vlastním počítači | [Instalační návod](INSTALLATION.md) vás provede od Git LFS po první přihlášení. |
| Upravit grafiku nebo ovládání | Projděte si [sestavení klienta](Client/BUILD-CMAKE.md) a [nastavení grafiky](PATCHNOTES.md#grafika-482). |
| Opravit herní mechaniku | Začněte u [serveru Map](Servers/TMapSvr.Net/README.md) a ověřte chování proti [podkladům Gameforge](Gameforge/). |
| Spravovat místní server | Otevřete [návod ke konzoli Happy](Tools/Happy.Rust/README.md). |
| Vyvíjet 4OpenAdmin a 4OpenOrchestrator | Začněte [místním spuštěním, testy a plánem vývoje](Tools/4OpenAdmin/docs/README.md). |

## Stav vývoje

**4Open už vyvíjíme jako vlastní verzi 4Story na samostatné verzové větvi.** Vývoj pokračuje nezávisle na původním projektu 4Dev. Změny klienta a serverů zaznamenáváme v [přehledu změn 4Open](PATCHNOTES.md).

Česká verze 4Story 5.0.1 od Gameforge nám slouží jako [reference pro herní obsah](Gameforge/target.json). Číslování verzí 4Open je samostatné.

- **K dispozici** je klient s SDL3 a bgfx, sestavení pro [Windows](INSTALLATION.md#windows) a [Linux](INSTALLATION.md#linux), pět serverových služeb a [databázové migrace](Database/migrations/README.md).
- **Ověřujeme** návaznost úkolů, shodu herních dat s klientem a zachování postupu po odhlášení nebo restartu.
- **V .NET zbývá dokončit** samotný průběh zápasů BoW a BR a příjem záznamů přes UDP.

[Podrobný stav ověření hry](Gameforge/baseline-readiness.json) · [Přehled přechodu na .NET](Gameforge/dotnet-port.json)

## Architektura

Při místním spuštění běží herní klient přímo v systému. [Docker Compose](docker-compose.yml) zajišťuje serverové služby, SQL Server, import databází a testovací poštu v Mailpitu.

```mermaid
flowchart LR
    L["Spouštěč"] --> P[Patch]
    C["Herní klient"] --> A[Login]
    C --> M[Map]
    M <--> W[World]
    H["Konzole Happy"] --> T[Control]
```

| Služba | Co řeší |
|---|---|
| [Patch](Servers/TPatchSvr.Net/README.md) | Verze klienta a dostupné aktualizace |
| [Login](Servers/TLoginSvr.Net/README.md) | Přihlášení, vytváření a výběr postavy |
| [Map](Servers/TMapSvr.Net/README.md) | Pohyb, souboje, úkoly a interakce na mapě |
| [World](Servers/TWorldSvr.Net/README.md) | Koordinace map a událostí napříč světem |
| [4OpenOrchestrator](Servers/4OpenOrchestrator/README.md) | Dohled nad servery a správcovské příkazy |

## Vývoj a testy

Pro sestavení serverů potřebujete **.NET 10 SDK**. Po naklonování projektu spusťte v kořenové složce repozitáře následující příkazy.

```powershell
dotnet build Servers/Servers.Net.slnx -c Release
dotnet test Servers/Servers.Net.slnx -c Release
```

Testy závislé na SQL vyžadují další nastavení podle dokumentace konkrétní služby. Pro ověření změn ve hře použijte také skutečného klienta.

<details>
<summary>Kde najdu zdrojové soubory?</summary>

- [Client/](Client/) — klient v C++ a skripty pro jeho sestavení.
- [Game/](Game/) — herní data, [konfigurace](Game/config.ini) a cílová složka pro sestaveného klienta.
- [Servers/](Servers/) — aktivní implementace v adresářích `*.Net` a původní C++ servery pro srovnání.
- [Database/](Database/) — inicializace databází a migrace.
- [Lib/](Lib/) — engine, uživatelské rozhraní, síťová komunikace a knihovny třetích stran.
- [Tools/](Tools/) — spouštěč, editory a nástroje pro správu a ověřování dat.
- [Gameforge/](Gameforge/) — podklady pro porovnání herního obsahu a výsledky kontrol.

</details>

## Původ a licence

4Open navazuje na [fork 4Dev](https://github.com/t-vanek/4Dev) odvozený z [Pi-Bouf/4Dev](https://github.com/Pi-Bouf/4Dev). Děkujeme Zemi, Arazovi a všem dosavadním přispěvatelům.

Repozitář zatím nemá jednotnou projektovou licenci. Před dalším použitím či šířením kódu, herních dat nebo grafiky ověřte oprávnění pro danou část.
