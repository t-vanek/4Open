# 4OpenAdmin a Orchestrator · vývoj na místním počítači

4OpenAdmin je nástupce nástroje Happy pro správu služeb 4Open. Desktop v C# a Avalonii využívá osobní účet správce. Přes FourOpen.Orchestrator.Host sleduje provoz, připravuje a potvrzuje zásahy a zobrazuje jejich výsledky.

| Chci… | Kde začít |
|---|---|
| Pochopit přihlášení, tok dat a zpracování příkazu | [Architektura a mapa zdrojových souborů](ARCHITECTURE.md) |
| Zjistit, proč se aplikace takto chová | [Přijatá rozhodnutí a jejich důsledky](DECISIONS.md) |
| Vybrat další úkol a způsob ověření | [Plán vývoje](ROADMAP.md) |
| Upravit GameWorld v2, zjistit obsazenost a potvrdit restart hostitele | [Terminál a YAML](../../../docs/modularni-jadro/P4.md) · [Samostatná laboratoř pro Linux](../../../scripts/GameHostLab/README.md) |
| Zkontrolovat vzhled a práci s hláškami | [Vizuální styl a snímky z testů](../src/4OpenAdmin.Avalonia/STYLE.md) |
| Připojit desktop k prostředí | [Discovery a přihlášení](../DISCOVERY.md) · [Konfigurace FourOpen.Orchestrator.Host](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) |
| Dohledat vydané změny | [České poznámky](../../../PATCHNOTES.md#4openadmin-062) · [English release notes](../../../PATCHNOTES.en.md#4openadmin-062) |

## Aktuální vývoj desktopu 0.6.6

[Terminál](DOMAINS.md) vyhodnocuje dostupnost všech 30 příkazů společně pro nápovědu, F1, Tab a spuštění. U čekající operace doporučí další krok. Doplňování zohledňuje oprávnění k cíli, dostupnost Agenta i platnost náhledu před další aktualizací obrazovky. [Regresní testy](../tests/4OpenAdmin.Avalonia.Tests/CommandRegistryReviewTests.cs) pokrývají šest nálezů z review 0.6.5. Změny se týkají jen desktopu a nevyžadují migraci databáze.

## Předchozí vývoj desktopu 0.6.5

[Provozní konzole](DOMAINS.md) řadí 30 příkazů do skupin a kategorií. Začněte příkazem `help`, pro rychlý výpis použijte `commands` a pro hledání třeba `help --find map`. [Registr příkazů](ARCHITECTURE.md#registr-příkazů-065) sdílí definice s nápovědou, F1, doplňováním i spouštěním. [Testy registru](../tests/4OpenAdmin.Avalonia.Tests/CommandRegistryTests.cs) ověřují také změnu oprávnění a platnost náhledu zásahu. Verze knihovny, hostitele, Agenta i databáze zůstávají stejné jako u desktopu 0.6.4.

## Předchozí vývoj desktopu 0.6.4

[Terminál](DOMAINS.md) sleduje infrastrukturu a služby, zobrazuje grafy z měření v relaci a filtruje restarty. Příkazy `help monitor` a `help restarts` vysvětlí volby. Nápověda i doplňování respektují oprávnění. Změny pokrývají [regresní testy](../tests/4OpenAdmin.Avalonia.Tests/TerminalRegressionTests.cs) a [testy voleb a grafů](../tests/4OpenAdmin.Avalonia.Tests/TerminalOptionsTests.cs). Knihovna 4OpenAdmin.Client a Orchestrátor zůstávají na verzi 0.6.3, Agent na 0.6.1. Aktualizace desktopu nevyžaduje migraci databáze.

## Předchozí vývoj 0.6.3

Po přihlášení s oprávněním sledovat služby se otevře [provozní konzole](DOMAINS.md). Jde o jedinou pracovní plochu. Horní lišta zobrazuje prostředí a tlačítko pro odhlášení. Bez `services.read` se zobrazí důvod omezení přístupu. Příkaz `help` vypíše dostupné anglické příkazy, `help log` vysvětlí filtry. [Testy příkazů](../tests/4OpenAdmin.Avalonia.Tests/OperationsConsoleCommandTests.cs) pokrývají syntaxi, výběr cíle, kontrolu Patch i potvrzování. [Scénáře terminálu](../tests/4OpenAdmin.Avalonia.Tests/OperationsConsoleUxTests.cs) ověřují i chybějící registraci, čerstvost hlášení a klávesové zkratky. [Testy výpisu](../tests/4OpenAdmin.Avalonia.Tests/OperationsConsoleTests.cs) pokrývají práci s výpisem, ztrátu oprávnění, pozastavení a limit paměti.

[Průběh zásahu](REMOTE-CONTROL.md) odděluje výsledek příkazu od ověření provozu. Klient a Orchestrátor mají verzi 0.6.3, agent zůstává na 0.6.1. Po záloze databáze správy proveďte před spuštěním hostitele `--init-db`. Zkontrolujte [pravidla ověřování](../tests/4OpenAdmin.Client.Tests/ServiceReadinessTests.cs) i [testy průběhu v terminálu](../tests/4OpenAdmin.Avalonia.Tests/OperationsConsoleTests.cs).

## Předchozí vývoj 0.6.2

[Správa služby](REMOTE-CONTROL.md) používá postranní panel pro volbu zásahu a potvrzení dopadu. Nový detail a navigaci pokrývají [testy Avalonie](../tests/4OpenAdmin.Avalonia.Tests/ServicePanelTests.cs). Orchestrátor a agent zůstávají na verzi 0.6.1.

## Předchozí vývoj 0.6.1

[Obnova a údržba](REMOTE-CONTROL.md) přidávají potvrzovaná pravidla pro automatické spuštění po ověření zastavení, kontrolu dostupnosti Worldu a odstup mezi pokusy. Při přechodu z 0.6.0 spusťte `--init-db` i pro dosavadní instalace s řízením služeb.

## Předchozí vývoj 0.6.0

[Vzdálená správa](REMOTE-CONTROL.md) popisuje povolení zásahů, migraci přes `--init-db`, práci s historií a řešení nejistého výsledku. Ve výchozím nastavení agent zůstává v režimu dohledu.

## Předchozí vývoj 0.5.6

[Jednotná navigace](DOMAINS.md) propojuje všechny pohledy jednoho okna. [Detail služby](HERNI-SERVER.md) se otevírá přímo. Pro desktop, knihovnu a konzoli 0.5.6 zůstávají použitelné 4OpenOrchestrator 0.5.5 a 4OpenAgent 0.5.4.

## Předchozí vývoj 0.5.5

[Od instance ke službě](DOMAINS.md) popisuje přehled přihlášené instance, navigaci k herním serverům, společným službám a infrastruktuře, kompatibilitu a ověření po aktualizaci.

## Předchozí vývoj 0.5.4

[Instance a infrastruktura](INFRASTRUCTURE.md) popisuje přístup přes `IInstanceReader`, příkaz `instance` a měření Agenta. Desktop pro výběr Worldu respektuje aktuální viditelnost skupin v relaci.

## Předchozí vývoj 0.5.3

**[Herní server](HERNI-SERVER.md)** byl výchozí stránkou pro správce s dostupným Worldem ve verzi 0.5.3. Nasazení vyžaduje aktualizaci desktopu, Orchestratoru a pro hlášení kanálů také Worldu. Pro každou instanci nastavte zdroje údajů o skupinách a herních mapách. Agent a observer zůstávají na verzi 0.5.2.

## Předchozí vývoj 0.5.2

Výchozí revize [d5354f5](https://github.com/t-vanek/4Open/commit/d5354f5af132cf6723cb58db2d5f749978e5626d) obsahuje 0.2.1. Čísla verzí jednotlivých součástí najdete v aktuálním vývoji výše. [4OpenAgent](../../../Servers/4OpenAgent/README.md) sleduje Login, Patch, TLog, World a Mapy přidělené instanci.

**Přechod z 0.5.1 na 0.5.2.** Schéma se nemění. Aktualizujte všechny čtyři součásti včetně observeru podle [návodu agenta](../../../Servers/4OpenAgent/README.md). [Testy monitoringu](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/ServiceObservationTests.cs) pokrývají oddělené stavy procesů, CT a registrací Map.

**Přechod z 0.5.0 na 0.5.1.** Po zastavení hostitele a záloze spusťte `--init-db` pro registr instancí a služeb. [Návod](INSTANCES.md) a [ukázková konfigurace](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/instances.example.json) obsahují dvě instance a příklad přiřazení Map. Identitu služeb ověřují [testy registru](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/InstanceRegistryTests.cs).

**Dřívější přechod z 0.4.3 na 0.5.0.** [Nastavení instancí](INSTANCES.md) popisuje výběr v přihlašovacím okně, profil, omezení účtů a test dvou agentů. Při úplném schématu 0.4.3 není třeba migrace. Volba `Agents:Nodes` omezí každé okno na dohled nad jednou instancí a kontroly jejího Patch. Pro původní správu všech služeb ponechte nastavení bez tohoto seznamu.

**Dřívější přechod z 0.4.2 na 0.4.3.** Dokončete kontroly, zastavte hostitele a zálohujte databázi správy i deník agenta. Před spuštěním hostitele s povoleným agentem proveďte `--init-db`. [Provozní návod](../../../Servers/4OpenAgent/README.md) obsahuje postup výměny certifikátu, obnovy přístupu k deníku a test ve dvou kontejnerech.

**Dřívější přechod z 0.4.1 na 0.4.2.** Databáze se nemění. Aktualizujte hostitele, agenta a desktop. Zkontrolujte [oprávnění](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) a v detailu vzdáleného Patch otevřete **Otevřít instanci a kontroly**. Ověřte čitelnost deníku, požádejte o kontrolu a vyhledejte její ID. U účtu jen se čtením musí být historie dostupná bez tlačítka pro novou kontrolu.

**Dřívější přechod z 0.4.0 na 0.4.1.** Při použití agenta doplňte po záloze databáze tabulku `AgentProbes` pomocí `--init-db`. Zachovejte samostatný svazek deníku. [Jednorázovou kontrolu](../../../Servers/4OpenAgent/README.md) spouští místní správce z konzole hostitele.

**Přechod na 0.4.0.** Nechte doběhnout frontu, zastavte hostitele a zálohujte databázi správy i stav procesů. Nový host vyžaduje `--init-db` i bez agenta. Po výpadku zkontrolujte historii a [rezervace na serveru](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md). Pro návrat na předchozí sestavení musí být prázdná fronta i seznam rezervací.

**Dřívější přechod z 0.3.2 na 0.3.3.** Použijte celé vydání hostitele včetně nové knihovny `FourOpen.Orchestrator.Planning.dll`. Pokud používáte Docker, sestavte znovu obraz `controlsvr`. API v2, databáze, profily a certifikáty se nemění. U spuštěných služeb ověřte náhled před potvrzením. Pro ověření samotného náhledu ho stačí zrušit.

**Dřívější přechod z 0.3.1 na 0.3.2.** Nasaďte nejdřív hostitele a poté desktop. Není potřeba nová migrace, změna profilů ani výměna certifikátů. Po přihlášení zkontrolujte přehled služeb a oprávnění k zásahům. U instalace s agentem zkuste krátce přerušit pouze spojení 7444 a ověřte, že přehled dál rozlišuje stav procesu a odpověď CT.

**Přechod z 0.2.4.** [4OpenOrchestrator](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) nahrazuje TControl. Pro místní profil stačí po záloze a zastavení předchozího hostitele sestavit obrazy příkazem `docker compose -p 4open -f docker-compose.yml -f docker-compose.admin.yml up -d --build`. U vlastních instalací aktualizujte cestu ke spustitelnému souboru. Zachovejte profily, certifikáty a stav procesů.

Profil Dockeru `4open` od verze 0.2.4 přidává sekci **Globální služby**. Obsahuje Login, Patch a TLog. World a Mapy zůstávají u svého herního světa. Záhlaví ukazuje verzi a čas spuštění Orchestratoru. Podrobný stav relace najdete v Diagnostice. Konzole V2 nabízí příkazy `global`, `monitor` a `restart ID` s následným potvrzením plánu.

Při přechodu z 0.2.3 znovu spusťte `scripts/configure-local-server.ps1 -Admin` s cestou k zálohám a sestavte obě části Compose podle příkladu níže. Starý soubor `.runtime/config/control/appsettings.LocalDocker.json` obsahuje jen World a Mapu. Aktualizujte i control-helper. Společné služby mají vlastní [pravidla přístupu a interní porty](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md#globální-služby-v-preview13). [Rozsah nového TLogu](../../../Servers/TLogSvr.Net/README.md) zahrnuje provozní údaje pro lokální profil.

Pro přehled jednotlivých Map aktualizujte také TWorld.Server. V detailu Worldu nebo Mapy otevřete **Závislosti**. Počet hráčů u registrace udává, kolik postav World přiřazuje dané Mapě jako hlavní. Starší sestava může ukázat jen součet spojení. [Popis přenosu](ARCHITECTURE.md#registrace-mapy-ve-worldu) a [testy zobrazení](../tests/4OpenAdmin.Avalonia.Tests/WorldRegistrationTests.cs) pokrývají i odpojení a návrat služby.

Při práci na službách začněte [popisem pravidel 0.2.2](ARCHITECTURE.md#provozní-pravidla-022) a [regresními scénáři](../tests/4OpenAdmin.Avalonia.Tests/ReliabilityTests.cs). Rozsah zbývajícího ověření uvádí [plán](ROADMAP.md).

## Historický stav při předání 0.1.10

[Commit e133182](https://github.com/t-vanek/4Open/commit/e13318213844c31d84271d970e35885373a5c898) na větvi `main` zahrnuje změny 0.1.9 a 0.1.10. Na repozitář, který už tento commit obsahuje, dřívější patche neaplikujte. Pokud máte novější revizi, porovnejte změny od tohoto bodu a ponechte místní práci nedotčenou.

| Součást | Verze při předání | Projekt |
|---|---|---|
| Desktop | 0.1.10 | [4OpenAdmin.Avalonia](../src/4OpenAdmin.Avalonia/4OpenAdmin.Avalonia.csproj) |
| Klientská knihovna | 0.2.0-preview.9 | [4OpenAdmin.Client](../src/4OpenAdmin.Client/4OpenAdmin.Client.csproj) |
| Hostitel | 2.0.0-preview.9 | [FourOpen.Orchestrator.Host](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/FourOpen.Orchestrator.Host.csproj) |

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
| Desktop nenajde server | Bez profilu se ověřuje pouze `https://localhost:7443/`. Zkontrolujte adresu, důvěryhodnost certifikátu a běžící FourOpen.Orchestrator.Host. Pro LAN nebo VPN použijte [profil prostředí](../DISCOVERY.md). |
| Docker běží, přihlášení stále nefunguje | Výchozí [Compose](../../../docker-compose.yml) spouští [FourOpen.Orchestrator.Core](../../../Servers/4OpenOrchestrator/Dockerfile) na TCP 3615. Desktop potřebuje HTTPS rozhraní FourOpen.Orchestrator.Host. Pro zkoušku použijte [izolované prostředí](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md#izolovaná-zkouška). Pro jedno prostředí provozujte jediného správce procesů. |
| Přihlášení proběhlo, seznam je prázdný | Samostatný vývojový host bez herní topologie nemá služby k zobrazení. Pro kontrolu rozhraní použijte data v testech. |
| Služby jsou vidět, zásah není dostupný | Zkontrolujte aktuálnost snímku, oprávnění účtu a skupiny, režim správy procesu a schopnosti hostitele. |

Při změně serveru spusťte také `dotnet test Servers/4OpenOrchestrator/4OpenOrchestrator.slnx -c Release`. Pro SQL testy a zátěžové zkoušky platí [podmínky izolovaného běhu](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md#přechod-a-ověření). Zaznamenejte případné přeskočené testy. Hesla, soukromé klíče, skutečné profily a připojení k databázím ponechte mimo Git.

| Volitelná proměnná pro testy serveru | Účel |
|---|---|
| `TCONTROL_TEST_STATE` | [Ověření instalované procedury přihlášení](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/SqlServerTests.cs) v testovací databázi správy |
| `TCONTROL_TEST_GLOBAL` | [Čtení topologie](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Data.Tests/TopologySmokeTests.cs) z vývojové TGlobal |
| `TCONTROL_TEST_SQL_SANDBOX` | [Integrační test SQL Serveru](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/EndToEndTests.cs) vytváří a odstraňuje vlastní databázi na vyhrazeném vývojovém serveru |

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

Importér má po dokončení skončit s kódem 0. FourOpen.Orchestrator.Host při startu provede `--init-db` nad samostatnou databází `FourOpenControl`. Pro desktop počkejte, až kontroly HTTPS vrátí `https://localhost:7443/`. Při spuštění v režimu Development bez nastavených certifikátů pro tokeny hostitel stále používá dočasné klíče a po restartu vyžaduje nové přihlášení. Tento profil je určen pro jediný vývojový počítač.

### První účet pro čtení

Herní účet neplatí pro správu. Následující příkazy vytvoří účet s rolí 7 pro čtení služeb. Zvolte vlastní jméno a heslo o 14 až 256 znacích. Heslo se zadává skrytě.

```powershell
$login = Read-Host 'Jméno operátora'
Read-Host 'Heslo operátora' -MaskInput | docker exec -i 4open-controlsvr dotnet FourOpen.Orchestrator.Host.dll --create-operator $login 7
dotnet run --project Tools/4OpenAdmin/src/4OpenAdmin.Avalonia -c Release
```

Po přihlášení uvidíte World a Mapu ve skupině Lapiris. Volba `Control__ConfiguredServersOnly=true` zachovává názvy skupin a typů z SQL a připojuje pouze služby z konfigurace. Starší zálohy mohou obsahovat další instance. Bez této volby se seznam služeb z SQL dál slučuje s konfigurací. Procesy kontejnerů spravuje Docker.

### Přístup operátorů od 0.1.20

4OpenAdmin 0.5.2 používá v původním režimu pro správu účtu 4OpenOrchestrator 0.5.2. Modul **Bezpečnost** se objeví po přihlášení k podporovanému hostiteli. Změny se týkají jen operátorů Orchestratoru. Před nasazením zálohujte databázi správy a odděleně uložte používané klíče a certifikáty. Příkaz `--init-db` doplní tabulky `LoginWindows` a `OperatorProfiles` bez přepsání stávajících účtů.

1. V **Bezpečnost → Můj účet → Ověřit nový e-mail** zadejte adresu a potvrďte vlastní heslo a případný aktuální kód MFA. V místním profilu otevřete [Mailpit](http://127.0.0.1:18025) a v **Potvrdit adresu** zadejte osm číslic. Zprávy z tohoto profilu zůstávají v testovací schránce. Používejte ji pouze na důvěryhodném vývojovém počítači.
2. Vyberte **Nastavit MFA a záložní kódy**. Ověřte své údaje. První řádek použijte jako tajný klíč TOTP. Dalších deset řádků uložte odděleně jako jednorázové záložní kódy. Při změně obrazovky zmizí. V **Aktivovat MFA** potvrďte kód z nové aplikace do deseti minut. Při chybném šestimístném kódu začněte nastavení znovu. Po aktivaci se přihlaste s dalším kódem.
3. **Zapomenuté heslo** vyžaduje předem potvrzenou adresu. Ověřovací kód platí 15 minut a povoluje nejvýše pět pokusů. Po ověření nastavte do deseti minut nové heslo délky 14 až 256 znaků. Dosavadní relace ztratí platnost. Druhý faktor zůstane aktivní.
4. **Obnovit přístup** vyžaduje heslo a záložní kód. Při ztrátě všech kódů použijte **Pomoc správce**. Správce s rolí 1 a právem číst audit najde žádost v **Bezpečnost → Žádosti o obnovu**. Po nezávislém ověření totožnosti uvede důvod, znovu se ověří a předá jednorázový kód oprávněnému uživateli bezpečným kanálem. Kód platí 15 minut. Záložní i schválený kód spotřebuje už pokus o ověření hesla.
5. Po opakovaných chybách otevřete kontrolní obrázek v prohlížeči a opište číslice do 4OpenAdmin. Obrázek generuje Orchestrator místně. Platí pro jeden pokus a nejvýše dvě minuty. Pokud kontrolu nelze dokončit, obraťte se na správce. Zrušení dočasné blokace nemaže pozastavení účtu správcem.

Pravidla, provozní nastavení a omezení popisuje [dokumentace hostitele](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md#ochrana-operátorů-v-preview10).

### Obnovení herní relace od 0.1.14-dev

Před aktualizací Worldu a Mapy aplikujte [migraci 062](../../../Database/migrations/062_map_recovery.sql). Pro návrat po restartu Mapy spusťte z adresáře `Game` nově sestavený klient příkazem `.\x64\TClient.exe 127.0.0.2 4816` a přihlaste se do hry. Po výpadku nechte klienta spuštěného. Na obnovení spojení má až 75 sekund. Běžné odhlášení návrat vypne.

Pokud 4OpenAdmin hlásí **Nesouhlasí počet hráčů**, porovnejte registrace postav v protokolech Worldu a Mapy. [Výsledky zkoušky v Dockeru](ROADMAP.md#obnovení-herní-relace-v-0114-dev) zahrnují dva restarty Mapy ve stejné relaci.

### Ovládání Worldu a Mapy od 0.1.13-dev

V **Služby → Lapiris → detail služby → Přehled** vyberte **Spustit** u zastaveného kontejneru nebo **Restartovat** či **Zastavit** u běžícího. Před potvrzením zkontrolujte prostředí, cíl, dopad na hráče a čas měření. **Obnovit spojení** obnovuje jen spojení Orchestratoru se službou. Účet pro čtení z příkladu výše nemůže provádět zásahy.

Zásah do Worldu může přerušit hru i na Mapě. Příkaz dostane jen vybraný kontejner. Po spuštění vyčkejte na odpovědi herní služby a ověřte spojení s Worldem. Výsledek příkazu najdete v **Operacích**. Automatické spouštění kontejnerů řídí Docker.

Profil připojuje Docker socket pouze do `control-helper`. Tento přístup dává samotnému pomocnému procesu rozsáhlá práva nad Dockerem. Pomocný kontejner nemá síť ani otevřený port. Orchestrator má přístup k jeho omezenému [rozhraní](ARCHITECTURE.md#ovládání-kontejnerů-v-projektu-4open) přes sdílený svazek. Při aktualizaci fungující instalace se stálými klíči stačí z kořene repozitáře spustit

```powershell
docker compose -p 4open -f docker-compose.yml -f docker-compose.admin.yml up -d --build --no-deps control-helper controlsvr
```

## Jak navázat v novém vlákně Codexu

Pravidla práce najdete v [AGENTS.md](../../../AGENTS.md). Pro první kontrolu můžete použít tento text.

> Pokračujeme lokálně na 4OpenAdmin. Přečti AGENTS.md a Tools/4OpenAdmin/docs/README.md. Porovnej aktuální revizi se stavem při předání, zachovej místní změny a ověř sestavení a testy 4OpenAdmin. Podle ROADMAP.md vyber nejbližší neověřený scénář. Odděl výsledky simulace od běhu na skutečném serveru. Výsledek shrň česky. Zatím neupravuj aplikaci ani neprováděj zásahy na serveru.

Ke každé další změně udržujte odpovídající dokument. Rozhodnutí a jejich důvody patří do DECISIONS, plán a zbývající ověření do ROADMAP, skutečné rozhraní do ARCHITECTURE a pravidla vzhledu do STYLE. Změny vydávané uživatelům popište v obou jazykových verzích PATCHNOTES.

## Historické podklady

[Inventura migrace v preview.5](4OpenAdmin-stav-migrace-preview5.csv) rozlišuje 41 původních vstupů správce a 14 zpráv herních služeb. V době inventury mělo osm vstupů protějšek ve v2, jeden samostatný vstup pro čtení byl záměrně vyřazen a 32 zbývalo přenést. Před plánováním konkrétní funkce ověřte současné [kontrakty](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Contracts/), hostitele a dostupnost v desktopu zvlášť.

[Původní plán](history/TControl-plan-vyvoje.md) · [Návrh TControl v2](history/TControl-2-navrh.md) · [Návrh API klienta](history/4OpenAdmin-API.md) · [Migrace z Happy](history/Happy-migrace.md) · [Analýza Discovery](history/4OpenAdmin-discovery-analyza.md) · [Revize 0.1.5](history/TControl-revize-4OpenAdmin-0.1.5.md)
