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

## Místní Docker pro 4OpenAdmin ve Windows

Od sestavení 0.1.12-dev spusťte před prvním nasazením znovu přípravu s přepínačem `-Admin`. [Příprava klíčů](../../../scripts/initialize-admin-keys.ps1) uloží oddělené podpisové a šifrovací certifikáty do chráněné složky `.runtime/certs/admin/tokens`. Při dalším spuštění zachová platné klíče. Compose je připojí jen pro čtení. Po prvním přechodu z dočasných klíčů se přihlaste znovu. Při dalších restartech hostitele mohou platné tokeny pokračovat se stejnou databází, adresou a klíči.

Pro samostatnou vývojovou instalaci použijte [doplňkový soubor Compose](../../../docker-compose.admin.yml). Projekt `4open` má vlastní kontejnery, síť a datové svazky. Původní `araz` může zůstat spuštěný. Příkazy spouštějte z kořene v PowerShellu 7.4 nebo novějším. Potřebujete Docker Compose s podporou `!override`, důvěryhodný vývojový certifikát .NET pro localhost a složku s oběma [zálohami](../../../INSTALLATION.md).

```powershell
.\scripts\configure-local-server.ps1 -Admin -BackupDirectory 'C:\cesta\k\zaloham'
docker compose -p 4open -f docker-compose.yml -f docker-compose.admin.yml up -d --build
docker compose -p 4open -f docker-compose.yml -f docker-compose.admin.yml ps -a
docker logs --tail 10 4open-mssql-importer
(Invoke-RestMethod https://localhost:7443/.well-known/openid-configuration).issuer
```

Přepínač `-Admin` nastaví herní adresu `127.0.0.2` a exportuje certifikát s heslem do chráněné složky `.runtime`. Používejte jej i při opakované konfiguraci. V tomto režimu je Login na portu 4816, Map na 5816 a Patch na 3716. SQL poslouchá na `127.0.0.1:21433`, Mailpit na `http://127.0.0.1:18025`. Pro zkrácení příkazů ve Windows lze v místním `.env` nastavit `COMPOSE_FILE='docker-compose.yml;docker-compose.admin.yml'`. Samotný základní soubor vybírá projekt `araz`.

Importér má po dokončení skončit s kódem 0. TControl.Host při startu provede `--init-db` nad samostatnou databází `FourOpenControl`. Pro desktop počkejte, až kontroly HTTPS vrátí `https://localhost:7443/`. Při spuštění v režimu Development bez nastavených certifikátů pro tokeny hostitel stále používá dočasné klíče a po restartu vyžaduje nové přihlášení. Tento profil je určen pro jediný vývojový počítač.

### První účet pro čtení

Herní účet neplatí pro správu. Následující příkazy vytvoří účet s rolí 7 pro čtení služeb. Zvolte vlastní jméno a heslo o 14 až 256 znacích. Heslo se zadává skrytě.

```powershell
$login = Read-Host 'Jméno operátora'
Read-Host 'Heslo operátora' -MaskInput | docker exec -i 4open-controlsvr dotnet TControl.Host.dll --create-operator $login 7
dotnet run --project Tools/4OpenAdmin/src/4OpenAdmin.Avalonia -c Release
```

Po přihlášení uvidíte World a Mapu ve skupině Lapiris. Volba `Control__ConfiguredServersOnly=true` zachovává názvy skupin a typů z SQL a připojuje pouze služby z konfigurace. Starší zálohy mohou obsahovat další instance. Bez této volby se seznam služeb z SQL dál slučuje s konfigurací. Procesy kontejnerů spravuje Docker.

### Přístup operátorů od 0.1.20

4OpenAdmin 0.1.20 používá pro správu účtu TControl.Host 2.0.0-preview.10. Modul **Bezpečnost** se objeví po přihlášení k podporovanému hostiteli. Změny se týkají jen operátorů TControlu. Před nasazením zálohujte databázi správy a odděleně uložte používané klíče a certifikáty. Příkaz `--init-db` doplní tabulky `LoginWindows` a `OperatorProfiles` bez přepsání stávajících účtů.

1. V **Bezpečnost → Můj účet → Ověřit nový e-mail** zadejte adresu a potvrďte vlastní heslo a případný aktuální kód MFA. V místním profilu otevřete [Mailpit](http://127.0.0.1:18025) a v **Potvrdit adresu** zadejte osm číslic. Zprávy z tohoto profilu zůstávají v testovací schránce. Používejte ji pouze na důvěryhodném vývojovém počítači.
2. Vyberte **Nastavit MFA a záložní kódy**. Ověřte své údaje. První řádek použijte jako tajný klíč TOTP. Dalších deset řádků uložte odděleně jako jednorázové záložní kódy. Při změně obrazovky zmizí. V **Aktivovat MFA** potvrďte kód z nové aplikace do deseti minut. Při chybném šestimístném kódu začněte nastavení znovu. Po aktivaci se přihlaste s dalším kódem.
3. **Zapomenuté heslo** vyžaduje předem potvrzenou adresu. Ověřovací kód platí 15 minut a povoluje nejvýše pět pokusů. Po ověření nastavte do deseti minut nové heslo délky 14 až 256 znaků. Dosavadní relace ztratí platnost. Druhý faktor zůstane aktivní.
4. **Obnovit přístup** vyžaduje heslo a záložní kód. Při ztrátě všech kódů použijte **Pomoc správce**. Správce s rolí 1 a právem číst audit najde žádost v **Bezpečnost → Žádosti o obnovu**. Po nezávislém ověření totožnosti uvede důvod, znovu se ověří a předá jednorázový kód oprávněnému uživateli bezpečným kanálem. Kód platí 15 minut. Záložní i schválený kód spotřebuje už pokus o ověření hesla.
5. Po opakovaných chybách otevřete kontrolní obrázek v prohlížeči a opište číslice do 4OpenAdmin. Obrázek generuje TControl místně. Platí pro jeden pokus a nejvýše dvě minuty. Pokud kontrolu nelze dokončit, obraťte se na správce. Zrušení dočasné blokace nemaže pozastavení účtu správcem.

Pravidla, provozní nastavení a omezení popisuje [dokumentace hostitele](../../../Servers/TControlSvr.Net/TControl.Host/README.md#ochrana-operátorů-v-preview10).

### Obnovení herní relace od 0.1.14-dev

Před aktualizací Worldu a Mapy aplikujte [migraci 062](../../../Database/migrations/062_map_recovery.sql). Pro návrat po restartu Mapy spusťte z adresáře `Game` nově sestavený klient příkazem `.\x64\TClient.exe 127.0.0.2 4816` a přihlaste se do hry. Po výpadku nechte klienta spuštěného. Na obnovení spojení má až 75 sekund. Běžné odhlášení návrat vypne.

Pokud 4OpenAdmin hlásí **Nesouhlasí počet hráčů**, porovnejte registrace postav v protokolech Worldu a Mapy. [Výsledky zkoušky v Dockeru](ROADMAP.md#obnovení-herní-relace-v-0114-dev) zahrnují dva restarty Mapy ve stejné relaci.

### Ovládání Worldu a Mapy od 0.1.13-dev

V **Služby → Lapiris → detail služby → Přehled** vyberte **Spustit** u zastaveného kontejneru nebo **Restartovat** či **Zastavit** u běžícího. Před potvrzením zkontrolujte prostředí, cíl, dopad na hráče a čas měření. **Obnovit spojení** obnovuje jen spojení TControlu se službou. Účet pro čtení z příkladu výše nemůže provádět zásahy.

Zásah do Worldu může přerušit hru i na Mapě. Příkaz dostane jen vybraný kontejner. Po spuštění vyčkejte na odpovědi herní služby a ověřte spojení s Worldem. Výsledek příkazu najdete v **Operacích**. Automatické spouštění kontejnerů řídí Docker.

Profil připojuje Docker socket pouze do `control-helper`. Tento přístup dává samotnému pomocnému procesu rozsáhlá práva nad Dockerem. Pomocný kontejner nemá síť ani otevřený port. TControl má přístup k jeho omezenému [rozhraní](ARCHITECTURE.md#ovládání-kontejnerů-v-projektu-4open) přes sdílený svazek. Při aktualizaci fungující instalace se stálými klíči stačí z kořene repozitáře spustit

```powershell
docker compose -p 4open -f docker-compose.yml -f docker-compose.admin.yml up -d --build --no-deps control-helper controlsvr
```

## Jak navázat v novém vlákně Codexu

Pravidla práce najdete v [AGENTS.md](../../../AGENTS.md). Pro první kontrolu můžete použít tento text.

> Pokračujeme lokálně na 4OpenAdmin. Přečti AGENTS.md a Tools/4OpenAdmin/docs/README.md. Porovnej aktuální revizi se stavem při předání, zachovej místní změny a ověř sestavení a testy 4OpenAdmin. Podle ROADMAP.md navrhni první ověřitelný úkol pro 0.1.11. Výsledek shrň česky. Zatím neupravuj aplikaci ani neprováděj zásahy na serveru.

Ke každé další změně udržujte odpovídající dokument. Rozhodnutí a jejich důvody patří do DECISIONS, plán a zbývající ověření do ROADMAP, skutečné rozhraní do ARCHITECTURE a pravidla vzhledu do STYLE. Změny vydávané uživatelům popište v obou jazykových verzích PATCHNOTES.

## Historické podklady

[Inventura migrace v preview.5](4OpenAdmin-stav-migrace-preview5.csv) rozlišuje 41 původních vstupů správce a 14 zpráv herních služeb. V době inventury mělo osm vstupů protějšek ve v2, jeden samostatný vstup pro čtení byl záměrně vyřazen a 32 zbývalo přenést. Před plánováním konkrétní funkce ověřte současné [kontrakty](../../../Servers/TControlSvr.Net/TControl.Contracts/), hostitele a dostupnost v desktopu zvlášť.

[Původní plán](history/TControl-plan-vyvoje.md) · [Návrh TControl v2](history/TControl-2-navrh.md) · [Návrh API klienta](history/4OpenAdmin-API.md) · [Migrace z Happy](history/Happy-migrace.md) · [Analýza Discovery](history/4OpenAdmin-discovery-analyza.md) · [Revize 0.1.5](history/TControl-revize-4OpenAdmin-0.1.5.md)
