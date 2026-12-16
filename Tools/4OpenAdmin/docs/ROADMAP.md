# Plán vývoje 4OpenAdmin

[Stav vydané verze](README.md) · [Architektura](ARCHITECTURE.md) · [Rozhodnutí](DECISIONS.md)

## Přejímka nového výpisu

Na Windows ověřte systémovou schránku, uložení TXT a JSON přes dialog souborů a výběr při vysokém DPI. S živým hostitelem porovnejte výpis Mapy a Worldu po stejném zásahu, včetně odpojení během ověřování. Interní logy procesů nejsou součástí výpisu monitoringu.

## Přejímka 0.6.3

Na Windows při škálování 100, 125 a 150 % ověřte pracovní plochu od přihlášení přes filtrování výpisu po zobrazení stavu služby. Během příjmu zpráv označte a zkopírujte část výpisu. Ověřte dlouhé názvy a návrat z hledání přes Esc.

Na izolované instanci s reálnými službami ověřte restart Worldu s postupným návratem Map, zpožděný seznam registrací, nedostupné CT a řízené zastavení. Během čekání zavřete desktop. Po přihlášení porovnejte výstup příkazů `operations`, `verify <id>` a `progress GUID`. Na Windows ověřte čitelnost delších názvů a ovládání terminálu při různých měřítkách.

## Přejímka 0.6.2

Na Windows při škálování 100, 125 a 150 % vyzkoušejte změnu šířky okna, ovládání klávesnicí, přepínání služeb a dlouhý náhled Worldu. Se skutečným agentem v testovací instanci ověřte odebrání oprávnění před potvrzením a ztrátu odpovědi po odeslání. Dohledání má skončit u původní operace. Porovnejte přehled, historii a oznámení.

## Přejímka 0.6.1

U zastavených služeb povolte [obnovu](REMOTE-CONTROL.md) v době údržby Worldu. Ověřte pořadí spouštění, ztrátu CT za běhu procesu, restart hostitele během čekání a ruční zastavení. Na skutečném serveru prověřte chování při souběhu s místní politikou Dockeru. Další možností je plánovaná údržba s časovým oknem.

## Přejímka 0.6.0

Ověřte [vzdálené ovládání](REMOTE-CONTROL.md) na dvou strojích přes VPN. Otestujte skutečný Login, Patch, TLog, World a Mapy se zapnutým CT, ztrátu odpovědi při restartu a ruční vyřešení rezervace. Posuďte délku zastavení při provozním zatížení. Další samostatnou etapou jsou pravidla automatického restartu a plánovaná údržba.

## Přejímka 0.5.6

Z kanálu, procesů a upozornění otevřete stejnou službu. Ověřte shodnou cestu a návrat do správného výchozího pohledu. Při zúžení okna ověřte číslo služby, skryté položky cesty a ovládání klávesnicí. V testovacím prostředí ověřte odebrání přístupu ke skupině a zánik cíle během náhledu zásahu.

## Přejímka 0.5.5

Ověřte [cestu od instance ke službě](DOMAINS.md) v oknech se dvěma různými agenty. Porovnejte přehled s podrobnostmi serveru a při výpadku měření zkontrolujte přechod na stav bez aktuálních dat. Na Windows ověřte rozložení při změně měřítka a ovládání klávesnicí.

## Další ověření dohledu

Při [přejímce](INSTANCES.md) porovnejte proces, odpověď CT, členství Map a počet hráčů se skutečným provozem dvou instancí. Vypněte zvlášť jednu Mapu, observer a síť agenta. Ověřte obnovení dat a viditelnost podle skupin přes VPN a na Windows při různém DPI.

Pro 0.5.3 navrhujeme historii dostupnosti, měření CPU a paměti s omezenou dobou uložení a upozornění na trvající výpadky. Vzdálené změny procesů vyžadují vlastní návrh oprávnění a obnovy po přerušení operace.

## 0.5.1 a další ověření

Ověřte migraci na kopii skutečné databáze s více agenty, přiřazení Map, filtry oprávnění a obnovu původních GUID včetně historie po restartu. Před nasazením zkontrolujte Windows, VPN a skutečný Patch přes CT. Pro 0.5.2 rozšiřte zdroje měření na Login, TLog, World a Map podle přidělených GUID. Počítejte s rozdílem mezi chybějícím vzorkem, zastaveným procesem a ztrátou spojení CT. Doplňte porovnání očekávané a živé registrace Map. Vzdálené zásahy vyžadují další samostatnou etapu.

## 0.5.0 a další ověření

Proveďte [přejímku dvou instancí](INSTANCES.md) na oddělených strojích přes VPN se skutečnými Patch, CT a desktopem ve Windows. Zkontrolujte i obnovu po restartu, změnu přístupů a popisky ve dvou oknech při různém DPI. Před změnami topologie doplňte trvalou ochranu před opětovným použitím identifikátorů jiné instance. Před rozšířením na Login, TLog, World a Map vyřešte oddělenou identitu každé služby a vazby mezi nimi.

## 0.4.3 a další ověření

[Laboratorní test obnovy](../../../Servers/4OpenAgent/README.md) pokrývá oddělené kontejnery s mTLS, simulovaným observerem a vlastními databázemi. Před nasazením ověřte fyzicky oddělené stroje přes VPN, skutečný Patch a CT, ztrátu sítě během měření, nedostatek místa a rotaci certifikátu v prostředí správce. Při obnově starší zálohy se stejnou identitou chybí automatické rozpoznání ztracených záznamů. Další vývoj by měl porovnat potvrzené kroky hostitele a agenta a zobrazit nesoulad v Uzlech bez opakování měření. Vzdálené změny procesu zůstávají vypnuté.

## 0.4.2 a další ověření

Dalším krokem je provozní zkouška jednoho uzlu Patch na dvou strojích přes VPN. Porovnejte hlášení v Avalonii s reálným procesem a stavem CT. Vypněte observer, obnovte ho, přerušte připojení po přijetí kontroly a porovnejte ID kroku a počet měření v obou denících. Ověřte roli se čtením, omezení skupiny 0, odvolání certifikátu, zaplněný disk, výměnu svazku a návrat z konzistentní zálohy. Zaznamenejte časy a výsledky. Start, Stop a Restart na dálku zůstávají mimo pilot.

## 0.4.1 a další ověření

Ověřte kontrolu Patch na dvou strojích přes VPN, ztrátu odpovědi po zápisu na uzlu, výměnu certifikátu, plný disk a návrat ze zálohy. Před povolením zásahů připravte pravidla obnovy při ztrátě části deníku, autorizaci operátora, vazbu na rezervace a ověření instance před účinkem. Zásahy na dálku jsou nadále vypnuté.

## 0.4.0 a další ověření

Ověřte v izolovaném nasazení výpadek hostitele při zastavení Worldu, obnovu po restartu operačního systému, uvolnění po kontrole a návrat na 0.3.3 s prázdnou frontou i seznamem rezervací. Prověřte skutečné kontejnery a pomalý Docker. Před souběžným spouštěním nezávislých zásahů změřte kapacitu ovladačů. Vzdálený Patch zatím pouze sledujeme. Pro ovládání bude potřeba trvalý deník kroků na uzlu, dohledání výsledku a testy výpadků obou stran.

## 0.3.3 a další ověření

Výpočet náhledu a kontrola identity jsou oddělené od ovladačů. [Porovnávací testy](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/PlannerParityTests.cs) pokrývají World, Map, Login, Patch a TLog. Před nasazením ověřte reálné kontejnery, dlouhé zastavení Worldu a výměnu instance mezi náhledem a potvrzením.

## 0.3.2 a další ověření

Sběr stavu je oddělený od SQL a odesílání do desktopu. Služba nabízí typovanou vazbu zdroje, ovladače a podporovaných akcí. Ověřte v delším běhu více relací, pomalého příjemce a návrat po ztrátě databáze. Sledujte četnost obnovy úplného snímku a stáří měření.

## 0.3.1 a další ověření

[4OpenAgent](../../../Servers/4OpenAgent/README.md) je volitelný pilot pro sledování jediného vzdáleného Patch. Před nasazením ověřte samostatné stroje přes VPN, výpadek každé cesty, odvolání a výměnu certifikátu, obnovu po restartu, staršího klienta a skutečný launcher. Před povolením vzdáleného Start a Stop bude potřeba trvalá rezervace cíle, lokální deník operací a dohledání výsledku po pádu obou stran.

## 0.3.0 a další ověření

Login, Patch a TLog jsou součástí přehledu a správy profilu Dockeru. Před nasazením ověřte nový profil s obnovenými zálohami hry a skutečným launcherem. Ověřte přihlášení po restartu Login, dostupnost aktualizací po restartu Patch a návrat zpráv po restartu TLogu. Zásah do Worldu nesmí měnit společné služby. Samostatnou etapou zůstává rozhodnutí o migraci historického archivu TLogu do SQL včetně ochrany osobních údajů a retenční politiky.

## 0.2.3 a další ověření

Při přejímce 0.2.2 ověřte hlavní okno ve Windows při 100 %, 125 % a 150 % DPI. V izolované sestavě s běžícími herními kontejnery ověřte příchod hráče mezi náhledem a potvrzením, přerušení spojení při restartu a návrat registrací po obnovení Worldu. Sledujte ID operace a počet skutečně odeslaných příkazů. Jedno potvrzení smí způsobit nejvýše jeden zásah.

V 0.2.3 je připraven přehled jednotlivých registrací. V izolované sestavě ověřte dvě Mapy se stejným počtem hráčů, výpadek spojení jedné z nich s Worldem a návrat pod stejným číslem instance. Ověřte také kombinaci se starším Worldem. Další návrhy zahrnují plánovanou údržbu, historii incidentů a správu herního světa.

## Zabezpečení operátorů v 0.1.20

Etapy 0.1.15 až 0.1.20 jsou spojené v jednom místním sestavení pro Windows. [Návod pro účet operátora](README.md#přístup-operátorů-od-0120) popisuje nastavení e-mailu a MFA. Původní návrhy pro starší verze níže zachycují tehdejší pořadí prací.

15. prosince 2026 jsme v Dockeru `4open` nasadili FourOpen.Orchestrator.Host preview.10 a doplnili tabulky správy. Před nasazením proběhla záloha FourOpenControl v režimu COPY_ONLY s kontrolou RESTORE VERIFYONLY. Herní služby zůstaly spuštěné.

- **Živý Orchestrator a SQL.** Klientská knihovna ověřila oddělení rolí 1 a 7, doručení do místního Mailpitu přes TLS, reset hesla, odmítnutí opakovaného kódu a potvrzení, ukončení staré relace, registraci a náhradu TOTP pomocí záložního kódu. Po restartu Orchestratoru se správce automaticky připojil a druhý účet se přihlásil s novým TOTP.
- **Regresní test.** Při opakovaném resetu původně zůstala rezervace odpojené relace. [Sessions](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Security/Sessions.cs) odstraňuje neplatnou rezervaci podle bezpečnostního razítka. [Test](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/SessionTests.cs) chrání i zákaz duplicitního přihlášení a platný návrat po běžném výpadku.
- **Avalonia Headless.** Simulovaná data pokrývají přihlášení, obnovu, CAPTCHA, odpočet a modul Bezpečnost ve dvou velikostech. Živý test ověřil vydání a načtení kontrolního obrázku. Ruční přepis obrázku, produkční SMTP a kontrola přístupnosti čtečkou obrazovky zůstávají k ověření.

V sestavení Release prošlo 200 klientských a 165 serverových testů včetně čtyř volitelných SQL kontrol.

## Návrh pro 0.1.11 · správa služeb ve Windows

**První místní úkol** je zopakovat [testy a spuštění](README.md#první-místní-běh) na Windows a porovnat [referenční obrazovky](../src/4OpenAdmin.Avalonia/STYLE.md#kontrola-vzhledu). Zapište revizi, verzi SDK, velikost okna, měřítko Windows a rozdíly proti očekávání. U každé nalezené chyby doplňte postup reprodukce, opravu a příslušný test.

| Priorita | Scénář | Jak poznáme úspěch |
|---|---|---|
| 1 | Okna 860 × 650 a 1200 × 800, měřítko 100 %, 125 % a 150 % | Hláška, cílová služba a další krok jsou čitelné. Klávesnicí lze otevřít detail a vrátit se k původnímu výběru. Zaznamenejte také kombinace, které se na daný monitor nevejdou. |
| 2 | Vybrat World, otevřít náhled, změnit řazení, přijmout nový snímek | Pouhé přesunutí řádku zachová cíl. Změna cíle či relevantního stavu zneplatní původní náhled. |
| 3 | Přerušit přenos při aktivním filtru K řešení a následně obnovit spojení | Na přehledu je vysvětlen výpadek monitoringu. Zásahy během výpadku nejsou dostupné. Po obnově se použije stejný filtr a čerstvá data. |
| 4 | Simulovat částečný výsledek zastavení Worldu a ztracenou odpověď | Správce rozpozná již provedený krok a dotčenou Mapu. Dohledání výsledku neodešle příkaz podruhé. Oprava vypnutého restartu ho nezapne. |
| 5 | Účet pouze pro čtení a účet s omezením na skupinu | Hláška doporučí dostupný krok. Server odmítne nepovolený zásah i při přímém volání API. |

Pro první čtyři scénáře využijte testovací relace v [testech Avalonie](../tests/4OpenAdmin.Avalonia.Tests/). Zkoušky skutečných procesů, ztráty spojení a rolí patří do izolovaného vývojového prostředí. Výsledky testů s náhradní relací a výsledky s běžícím hostitelem zapište odděleně.

### Místní ověření 15. prosince 2026

Výchozí revize `467539f`, Windows x64, SDK 11.0.101 a runtime .NET 10.0.16. V konfiguraci Release prošlo 175 testů 4OpenAdmin a 144 testů Orchestrator včetně SQL. Na Windows původně selhaly oba průchody přihlášením přes testovací Kestrel. Testovací certifikát se nyní na Windows načítá s uživatelským úložištěm klíče. Kontrola certifikátu zůstala zachovaná.

- **Simulovaná relace v Avalonia Headless.** V oknech 860 × 650 a 1200 × 800 otevřete řádek World klávesou Enter, stiskněte Escape a změňte řazení podle hráčů. Dříve fokus nepřešel do detailu a při recyklaci řádku mohl zmizet. [Regresní test](../tests/4OpenAdmin.Avalonia.Tests/ServiceOrderingTests.cs) kontroluje tlačítko zavření a návrat na stejnou službu i po přeskupení. V porovnání s referenčními snímky se liší vykreslení písma, cílová služba a další krok zůstávají čitelné.
- **Běžící Docker a vykreslení v Avalonia Headless.** [Lokální sestava](README.md#místní-docker-pro-4openadmin-ve-windows) načetla 61 migrací. Opakování importu žádnou nepřidalo. Původní přehled zahrnoval dalších devět instancí ze zálohy. [SQL test](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Core.Tests/ConfiguredTopologyTests.cs) ověřuje omezení na konfigurované služby. Přihlášení pouze pro čtení, kontrola stavu přes SignalR, aktuální odpovědi Worldu i Mapy a otevření a zavření detailu klávesnicí prošly v obou velikostech. Při prvním dotazu po novém nasazení jednou vypršel limit vyhledání hostitele. Opakovaná spojení uspěla.
- **Nativní Windows.** Přihlašovací okno sestavení win-x64 odpovídalo při 96 DPI (100 %) a ukončilo se s kódem 0. Pro hlavní okno zbývá ověřit skutečná měřítka monitoru 100 %, 125 % a 150 %. Živá zkouška nezastavovala herní služby.

### Navazující ověření scénářů 2 až 5

Ve stejné pracovní kopii po úpravách prošlo v Release 181 testů 4OpenAdmin a 147 testů Orchestrator včetně SQL. Žádný test se nepřeskočil.

- **Simulovaná relace, scénář 2.** V okně 1200 × 800 [test řazení](../tests/4OpenAdmin.Avalonia.Tests/ServiceOrderingTests.cs) při otevřeném náhledu zastavení World 01 změní počet hráčů. Řádek se přesune a náhled zůstane. Změna restartu Map 01 ve stejné skupině náhled zruší. Příkaz se neodešle.
- **Simulovaná relace, scénář 3.** V okně 860 × 650 vyberte K řešení, vyhledejte „Spojení přerušeno“ a přerušte monitoring. Dříve zmizela i vybraná Map 01. [Testy výpadku](../tests/4OpenAdmin.Avalonia.Tests/ServiceAlertTests.cs) ověřují filtrování podle poslední živé hlášky a stavu, skrytí doporučení a zákaz zásahů. Po obnově vyhovuje filtru už jen Map 02. Samostatný test pokrývá překročení limitu odezvy mezi pořízením snímku a přerušením přenosu.
- **Simulovaná relace, scénář 4.** V okně 1380 × 850 se po zastavení World 01 zobrazí neúspěšné uložení restartu Map 01. Při doručené i ztracené odpovědi proběhne jedno odeslání a jedno dohledání. Náhled opravy zachová vypnutý restart.
- **Simulovaná relace, scénář 5.** Po omezení účtu na druhou skupinu nabízely přehled a historie opravu Map 01 v první skupině. Desktop nyní používá [rozsah relace](ARCHITECTURE.md#skupiny-povolené-pro-zásahy) i při potvrzení. [Historie](../tests/4OpenAdmin.Avalonia.Tests/RedesignTests.cs) dál zobrazuje původní výsledek. Pokud je oprava jediným povoleným zásahem, v detailu už není současně hláška o nedostupnosti zásahů.
- **Běžící testovací hostitel, scénář 5.** [Přímé volání přes SignalR](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/EndToEndTests.cs) s testovacími protějšky Map prošlo nad SQLite i izolovanou databází SQL Serveru. Hostitel povolil náhled obnovení spojení ve skupině 1, odmítl skupinu 2, globální AutoStart a zásah z účtu pouze pro čtení. [Kompatibilita](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/SessionCompatibilityTests.cs) zahrnuje JSON a MessagePack.

### Nasazení a kontrola 0.1.11-dev ve Windows

15. prosince 2026 jsme aktualizovali kontejner FourOpen.Orchestrator.Host v projektu `4open`. Správu procesů World a Map zajišťuje Docker. Běžící herní kontejnery zůstaly při aktualizaci v provozu. Po opravě vyhledávání a doplnění diagnostiky prošlo v Release 182 testů 4OpenAdmin a 148 testů Orchestrator včetně SQL, bez přeskočených testů.

- **Živý Docker.** Přihlášení, čtení auditu, aktuální odpovědi TWORLD_GSP a TMAP_GSP, náhled obnovení spojení a náhled oznámení prošly. Žádný náhled jsme nepotvrdili. [Test správy procesu](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/ManagedWorldScenario.cs) spouští a zastavuje samostatný testovací proces.
- **Katalog předmětů.** Dvě položky s prázdným názvem ve vývojové databázi způsobovaly při hledání podle čísla chybu `Malformed`. Po opravě v Orchestratoru jsme v Dockeru ověřili jeden výsledek pro ID 1, položku „Bez názvu“ pro ID 12080 a `EmptyUnverified` pro chybějící ID 77. [Regresní test](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/GameCommandTests.cs) používá testovací odpověď Worldu.
- **Nativní Windows.** Hlavní okno s živými daty v rozměrech 860 × 650 a 1200 × 800 na monitoru s pracovní plochou 3440 × 1392 při 100 % zobrazilo detail Mapy a počet spojení Worldu. Pro 125 % a 150 % jsme porovnali snímky vykreslené v odpovídajícím rozlišení. Skutečné přepnutí měřítka Windows na obě vyšší hodnoty zbývá ověřit.

### Obnova spojení na pozadí v 0.1.11-dev

- **Simulovaná relace.** [Test výpadku](../tests/4OpenAdmin.Avalonia.Tests/ServiceAlertTests.cs) v okně 860 × 650 ověřuje zachování přihlášení a filtru, upozornění na opakované připojování, blokování zásahů a návrat k čerstvým datům.
- **Běžící testovací hostitel.** [Testy přenosu](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/EndToEndTests.cs) přeruší WebSocket a odmítnou jeden pokus nad SQLite nebo pět pokusů nad SQL Serverem. Druhá varianta překročí 30sekundovou rezervaci relace. Další kontroly pokrývají přechodnou chybu HTTP 503 při výměně tokenu a odhlášení během čekání.
- **Živý Docker a Avalonia Headless.** Po přerušení WebSocketu testovacího účtu pouze pro čtení a dvou neúspěšných pokusech se klient sám připojil. V okně 860 × 650 zůstal dotaz `MAP` i otevřený detail TMAP_GSP. Návrat živých dat potvrdil také dotaz `Probe`. Herní služby a hostitel zůstaly v provozu.

### Stabilita v 0.1.12-dev

V Release 15. prosince 2026 prošlo 193 testů klienta a 148 testů Orchestrator včetně SQL. Žádný se nepřeskočil. Při opakování kontroly oprávnění se ukázalo, že přechod na nový token a aktualizace topologie po odebrání testovací Mapy mohou předběhnout dotaz. Test nyní počká na dokončení výměny tokenu a na živé snímky všech dotčených účtů. Po této úpravě prošly i tři další samostatné průchody nad SQLite.

Změny se týkají spojení desktopu s Orchestratorem. [Řízení obnovy a přihlášení](ARCHITECTURE.md#obnova-spojení-na-pozadí) odděluje zpoždění dat od ztráty spojení. Nová karta Diagnostika zůstává dostupná i během výpadku.

- **Simulace.** [Časové testy](../tests/4OpenAdmin.Client.Tests/ConnectionHealthTests.cs) posouvají hodiny o 24 hodin, ověřují hranice prodlev a omezenou velikost historie. [Avalonia Headless](../tests/4OpenAdmin.Avalonia.Tests/ConnectionPanelTests.cs) vykresluje oba stavy v oknech 860 × 650 a 1200 × 800.
- **Běžící testovací hostitel.** Po změně prodlev potřebuje varianta nad SQL Serverem devět odmítnutých pokusů, aby překročila rezervaci relace. SQLite pokrývá také ruční přeskočení prodlevy. Testy vyvolávají signály změny sítě a probuzení přímo v klientovi.
- **Izolovaný Docker.** Vývojový Orchestrator na portu 17443 používal vlastní SQLite, stálé podpisové a šifrovací klíče a účty pouze pro čtení. Klient obnovil spojení po restartu hostitele, po pozastavení na 43 sekund i po 100 přerušeních WebSocketu. Po vynuceném úklidu paměti nebyl přes slabé reference dostupný žádný ze 100 předchozích socketů.
- **Kontrola zamrznutí.** Při prodloužení limitu SignalR v testovacím klientu na tři minuty a pozastavení kontejneru na 52 sekund klient zaznamenal `NoResponse` a vrátil se k živým datům. Dále prošlo 8 640 dotazů `Probe` v rychlém sledu.
- **Deset minut bez přenosu.** Testovací klient přerušil WebSocket a po deset minut odmítal navázání spojení i požadavky na token. Časovač platnosti na straně klienta byl zkrácen na 15 sekund. Po obnovení přenosu se stejný klient připojil s obnoveným tokenem, zaznamenal jediný výpadek a ověřil aktuální instanci hostitele. Výpadek se týkal pouze testovacího klienta.
- **Živý Docker 4open.** Po přerušení testovacího spojení a dvou odmítnutých pokusech jsme ověřili ruční pokus, návrat k výběru TMAP_GSP a export bez hodnot obou tokenů. Hlavní kontejner se při ověření nerestartoval.
- **Zbývá ověřit** fyzické uspání počítače, skutečný přechod mezi Wi-Fi a LAN a 24 hodin nepřetržitého provozu s měřením CPU a paměti.

### Ovládání služeb v 0.1.13-dev

15. prosince 2026 prošlo v Release všech 196 testů klienta a 163 testů Orchestratoru. Proběhly i databázové testy SQL Serveru. Nic se nepřeskočilo.

- **Simulovaná relace.** [Testy Avalonia](../tests/4OpenAdmin.Avalonia.Tests/DockerActionTests.cs) pokrývají zobrazení tlačítek, náhled, změnu stavu během potvrzování, omezená oprávnění a ztrátu spojení. [Testy pomocného procesu](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/DockerControlTests.cs) ověřují přípustné cíle a odmítnutí jiných služeb a projektů.
- **Izolovaný Docker 4open-check.** Desktop přes běžící Orchestrator restartoval, zastavil a spustil každý ze dvou testovacích kontejnerů s jednoduchým procesem. Všech šest operací mělo výsledek `Applied`. Při výpadku pomocného kontejneru se zásahy zablokovaly a po obnovení se opět zpřístupnily.
- **Živý Docker 4open.** Po nasazení Orchestratoru a pomocného kontejneru jsme v Avalonia Headless ověřili náhledy pro roli 4 a režim čtení pro roli 7. Při následné zkoušce bez hráčů jsme přes 4OpenAdmin postupně zastavili, spustili a restartovali skutečnou Mapu a poté World. Všech šest operací skončilo stavem `Applied`. Ostatních šest kontejnerů běželo bez přerušení.
- **Automatické připojení.** Od potvrzení spuštění a restartu k čerstvým odpovědím obou služeb s jedním spojením ve Worldu uplynulo u Mapy 4,95 s a 6,96 s, u Worldu 9,42 s a 6,99 s. World po každém návratu zaznamenal registraci Mapy 1 na kanálu 1. Při nedostupném názvu Worldu Mapa sama zopakovala pokus po třech sekundách. Protokol Orchestratoru potvrdil všechna čtyři obnovení spojení.

### Restart s přihlášenou postavou v projektu 4open

Původní stav před opravou v 0.1.14-dev

15. prosince 2026 jsme spustili nativní TClient s jednorázovým přihlášením místního testovacího účtu v odděleném sestavení. Chování po odpojení zůstalo původní. Před každým restartem přes 4OpenAdmin evidovaly obě služby jednu postavu na kanálu 1. V obou případech Orchestrator potvrdil `Applied` a služby znovu odpovídaly. Obnovu postavy jsme sledovali dalších 70 sekund.

- **World.** Mapa se automaticky zaregistrovala. Klient zůstal ve hře, postava se pohybovala a nová poloha se při odchodu uložila. World po celou dobu hlásil nula postav, zatímco Mapa hlásila jednu. Při novém přihlášení proběhla registrace postavy znovu. [Připojení Mapy](../../../Servers/TMapSvr.Net/TMap.Server/Map/MapService.cs) oznamuje službu a kanály. [Registrace postavy](../../../Servers/TMapSvr.Net/TMap.Server/Map/MapService.Enter.cs) probíhá při vstupu do hry.
- **Mapa.** World uzavřel relaci postavy. TClient zobrazil chybu spojení na přihlašovací obrazovce. Po obnovení služeb obě hlásily nula připojených postav a v SQL nebylo aktivní přihlášení. Pro ověření návratu sledujte počet postav `Users` a záznam o vstupu konkrétní postavy. Počítadlo `ActiveUsers` Worldu zahrnovalo odpojený účet i po uzavření relace.

### Obnovení herní relace v 0.1.14-dev

15. prosince 2026 jsme v projektu `4open` nasadili migraci 062, World a Mapu. Přes 4OpenAdmin v Avalonia Headless jsme na živém Orchestratoru postupně potvrdili tři restarty s jednou postavou na Lapirisu, kanál 1. Oddělené sestavení nativního TClientu automatizovalo pouze první přihlášení testovacího účtu. Po celou zkoušku běžel stejný proces. Časy jsou v UTC.

| Služba | Potvrzení restartu | Registrace postavy | Obě služby hlásí jednoho hráče |
| --- | --- | --- | --- |
| World | 21:25:55,748 | 21:25:58 | 21:26:02,453 |
| Mapa | 21:26:53,109 | 21:26:57 | 21:26:59,542 |
| Mapa podruhé | 21:27:54,853 | 21:27:59 | 21:28:01,549 |

Při restartu Worldu zůstala postava ve hře. Po obou restartech Mapy se hra sama vrátila z načítací obrazovky. Pohyb mezi restarty se projevil v SQL. Postava, kanál a čas přihlášení `21:24:52.400` zůstaly stejné i při kontrole v 21:29:19. Po odhlášení záznam pro návrat zmizel. Současný výpadek obou služeb ani více hráčů jsme v Dockeru neověřovali.

Testy se simulovanými daty pokrývají [varování při rozdílu počtů](../tests/4OpenAdmin.Avalonia.Tests/PlayerCountTests.cs). Po obnově na živém hostiteli nevzniklo trvalé varování. [Samostatná zkouška v dočasné databázi](../../../scripts/test-map-recovery.ps1) ověřuje mimo jiné odmítnutí použitého a prošlého tokenu, jiné adresy a jiného serveru.

## Další vývoj závislostí

[Přenos registrací](ARCHITECTURE.md#registrace-mapy-ve-worldu) ověřují [TCP testy Worldu](../../../Servers/TWorldSvr.Net/TWorld.Server.Tests/ControlTests.cs), [testy pravidel](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/ServicePolicyTests.cs) a [scénáře v Avalonii](../tests/4OpenAdmin.Avalonia.Tests/WorldRegistrationTests.cs). Dřívější měření jedné relace v Lapirisu ověřovalo jen souhrnný počet spojení.

- Při živé zkoušce ověřit, že přepojení Mapy změní generaci její registrace. Pro nezávislé ověření identity procesu na obou spojeních by Mapa musela předávat stejný identifikátor také Orchestratoru.
- Porovnat doporučení systému s pozorovaným provozem včetně cyklů, chybějících služeb, údržby a návratu po výpadku.
- Před případným vynucováním pravidel rozhodnout, jak se zachová ruční zásah, AutoStart, audit a návrat k původnímu chování. Do té doby zůstává vyhodnocení poradní.

## Další migrace z Happy

1. Aktualizovat [inventuru preview.5](4OpenAdmin-stav-migrace-preview5.csv) porovnáním původních operací s kontrakty, hostitelem, konzolí a desktopem. Každou vrstvu posuzovat zvlášť.
2. Ověřit stránkování předverzí nad reprezentativní vývojovou databází TGlobal a poté zvážit obrazovku v Avalonii.
3. Určit pořadí správy účtů a MFA, moderace hráčů, časových plánů a herních událostí. Přihlášení s MFA už desktop podporuje.
4. Samostatně vyhodnotit specializované herní příkazy, distribuci souborů a aktualizace. Velopack zůstává možností k posouzení.
5. Před vyřazením starého rozhraní ověřit kompatibilitu, reálnou topologii, dlouhodobý běh, audit a návrat k předchozí verzi. [Návod hostitele](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md#přechod-a-ověření) popisuje i nastavení 24hodinového testu.
