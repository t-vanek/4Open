# 4OpenAdmin a TControl · vývoj na místním počítači

4OpenAdmin je nástupce nástroje Happy pro správu služeb 4Open. Desktop v C# a Avalonii využívá osobní účet správce. Přes TControl.Host sleduje provoz, připravuje a potvrzuje zásahy a zobrazuje jejich výsledky.

| Chci… | Kde začít |
|---|---|
| Pochopit přihlášení, tok dat a zpracování příkazu | [Architektura a mapa zdrojových souborů](ARCHITECTURE.md) |
| Zjistit, proč se aplikace takto chová | [Přijatá rozhodnutí a jejich důsledky](DECISIONS.md) |
| Vybrat další úkol a způsob ověření | [Plán vývoje](ROADMAP.md) |
| Zkontrolovat vzhled a práci s hláškami | [Vizuální styl a snímky z testů](../src/4OpenAdmin.Avalonia/STYLE.md) |
| Připojit desktop k prostředí | [Discovery a přihlášení](../DISCOVERY.md) · [Konfigurace TControl.Host](../../../Servers/TControlSvr.Net/TControl.Host/README.md) |
| Dohledat vydané změny | [České poznámky](../../../PATCHNOTES.md#4openadmin-0110) · [English release notes](../../../PATCHNOTES.en.md#4openadmin-0110) |

## Stav při předání

[Commit e133182](https://github.com/t-vanek/4Open/commit/e13318213844c31d84271d970e35885373a5c898) na větvi `main` zahrnuje změny 0.1.9 a 0.1.10. Na repozitář, který už tento commit obsahuje, dřívější patche neaplikujte. Pokud máte novější revizi, porovnejte změny od tohoto bodu a ponechte místní práci nedotčenou.

| Součást | Verze při předání | Projekt |
|---|---|---|
| Desktop | 0.1.10 | [4OpenAdmin.Avalonia](../src/4OpenAdmin.Avalonia/4OpenAdmin.Avalonia.csproj) |
| Klientská knihovna | 0.2.0-preview.9 | [4OpenAdmin.Client](../src/4OpenAdmin.Client/4OpenAdmin.Client.csproj) |
| Hostitel | 2.0.0-preview.9 | [TControl.Host](../../../Servers/TControlSvr.Net/TControl.Host/TControl.Host.csproj) |

V této verzi prošlo na Linuxu v konfiguraci Release všech 174 testů řešení 4OpenAdmin. Z toho bylo 45 testů Avalonie, 110 testů klienta a 19 integračních testů. Snímky vznikly v Avalonia Headless se Skia a testovacími daty. Balíček win-x64 byl sestaven. Spuštění ve Windows, chování při vyšším DPI a provoz se skutečnými herními službami zbývá ověřit. Testy serverového řešení mají samostatný běh.

## První místní běh

V lokálním Codexu otevřete kořen celého repozitáře `4Open`. Řešení odkazuje i na projekty pod `Servers`. Pro sestavení potřebujete .NET 10 SDK a při prvním obnovení balíčků přístup k NuGetu. Následující příkazy se spouštějí v PowerShellu z kořene.

```powershell
git status -sb
git log -1 --oneline
dotnet --list-sdks
dotnet test Tools/4OpenAdmin/4OpenAdmin.slnx -c Release
```

Příkaz `dotnet test` obnoví balíčky, sestaví projekty a spustí testy. Pro běžnou práci na UI stačí [testy Avalonie s vykreslením obrazovek](../src/4OpenAdmin.Avalonia/STYLE.md#kontrola-vzhledu). Nepotřebujete účet ani zálohy herních databází.

Pro ruční spuštění desktopu v grafickém prostředí použijte následující příkaz.

```powershell
dotnet run --project Tools/4OpenAdmin/src/4OpenAdmin.Avalonia -c Release
```

| Co vidím | Co ověřit |
|---|---|
| Desktop nenajde server | Bez profilu se ověřuje pouze `https://localhost:7443/`. Zkontrolujte adresu, důvěryhodnost certifikátu a běžící TControl.Host. Pro LAN nebo VPN použijte [profil prostředí](../DISCOVERY.md). |
| Docker běží, přihlášení stále nefunguje | Výchozí [Compose](../../../docker-compose.yml) spouští [TControl.Server](../../../Servers/TControlSvr.Net/Dockerfile) na TCP 3615. Desktop potřebuje HTTPS rozhraní TControl.Host. Pro zkoušku použijte [izolované prostředí](../../../Servers/TControlSvr.Net/TControl.Host/README.md#izolovaná-zkouška). Pro jedno prostředí provozujte jediného správce procesů. |
| Přihlášení proběhlo, seznam je prázdný | Samostatný vývojový host bez herní topologie nemá služby k zobrazení. Pro kontrolu rozhraní použijte data v testech. |
| Služby jsou vidět, zásah není dostupný | Zkontrolujte aktuálnost snímku, oprávnění účtu a skupiny, režim správy procesu a schopnosti hostitele. |

Při změně serveru spusťte také `dotnet test Servers/TControlSvr.Net/TControlSvr.slnx -c Release`. Pro SQL testy a zátěžové zkoušky platí [podmínky izolovaného běhu](../../../Servers/TControlSvr.Net/TControl.Host/README.md#přechod-a-ověření). Zaznamenejte případné přeskočené testy. Hesla, soukromé klíče, skutečné profily a připojení k databázím ponechte mimo Git.

| Volitelná proměnná pro testy serveru | Účel |
|---|---|
| `TCONTROL_TEST_STATE` | [Ověření instalované procedury přihlášení](../../../Servers/TControlSvr.Net/TControl.Host.Tests/SqlServerTests.cs) v testovací databázi správy |
| `TCONTROL_TEST_GLOBAL` | [Čtení topologie](../../../Servers/TControlSvr.Net/TControl.Data.Tests/TopologySmokeTests.cs) z vývojové TGlobal |
| `TCONTROL_TEST_SQL_SANDBOX` | [Integrační test SQL Serveru](../../../Servers/TControlSvr.Net/TControl.Host.Tests/EndToEndTests.cs) vytváří a odstraňuje vlastní databázi na vyhrazeném vývojovém serveru |

## Jak navázat v novém vlákně Codexu

Pravidla práce najdete v [AGENTS.md](../../../AGENTS.md). Pro první kontrolu můžete použít tento text.

> Pokračujeme lokálně na 4OpenAdmin. Přečti AGENTS.md a Tools/4OpenAdmin/docs/README.md. Porovnej aktuální revizi se stavem při předání, zachovej místní změny a ověř sestavení a testy 4OpenAdmin. Podle ROADMAP.md navrhni první ověřitelný úkol pro 0.1.11. Výsledek shrň česky. Zatím neupravuj aplikaci ani neprováděj zásahy na serveru.

Ke každé další změně udržujte odpovídající dokument. Rozhodnutí a jejich důvody patří do DECISIONS, plán a zbývající ověření do ROADMAP, skutečné rozhraní do ARCHITECTURE a pravidla vzhledu do STYLE. Změny vydávané uživatelům popište v obou jazykových verzích PATCHNOTES.

## Historické podklady

[Inventura migrace v preview.5](4OpenAdmin-stav-migrace-preview5.csv) rozlišuje 41 původních vstupů správce a 14 zpráv herních služeb. V době inventury mělo osm vstupů protějšek ve v2, jeden samostatný vstup pro čtení byl záměrně vyřazen a 32 zbývalo přenést. Před plánováním konkrétní funkce ověřte současné [kontrakty](../../../Servers/TControlSvr.Net/TControl.Contracts/), hostitele a dostupnost v desktopu zvlášť.

[Původní plán](history/TControl-plan-vyvoje.md) · [Návrh TControl v2](history/TControl-2-navrh.md) · [Návrh API klienta](history/4OpenAdmin-API.md) · [Migrace z Happy](history/Happy-migrace.md) · [Analýza Discovery](history/4OpenAdmin-discovery-analyza.md) · [Revize 0.1.5](history/TControl-revize-4OpenAdmin-0.1.5.md)
