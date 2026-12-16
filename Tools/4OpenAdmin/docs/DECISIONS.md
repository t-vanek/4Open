# Rozhodnutí pro vývoj 4OpenAdmin

[První spuštění](README.md) · [Architektura](ARCHITECTURE.md) · [Otevřené otázky](ROADMAP.md)

Tato rozhodnutí zachycují vývoj od verze 0.1.10. U každého je uveden důvod a důsledek, který je užitečné při změnách ověřit. Pokud se rozhodnutí změní, uveďte novou verzi, důvod a dopad na kompatibilitu.

## Jedna konzole po přihlášení

Správce pracuje s jedinou instancí v jednom terminálu. Odstranili jsme navigaci, nabídku nástrojů, zvoneček a samostatné panely včetně výběru služby na F2. Upozornění lze filtrovat ve výpisu. Přihlášení, MFA a odhlášení zůstávají dostupné přímo v aplikaci. Starší obrazovky slouží jen regresním testům modulů. Převod zbývajících nástrojů na příkazy je další krok.

## Kontroly ve výpisu

Při restartu Worldu dříve patřil řádek s chybějící registrací pouze Worldu. Filtr Mapy ho skryl a hledání jména vybrané služby záviselo na formátu řádku. Nyní se jedna událost najde podle kontrolované služby i cíle zásahu. Potvrzení registrace označí původní upozornění jako vyřešené jen pro stejnou službu a operaci. Pozastavený výpis si ponechá původní stav až do pokračování. Při psaní příkazů zůstává náhled i výsledek ve výpisu. Samostatný seznam služeb vyvolával dojem několika konzolí. Výpis proto využívá celou šířku a začíná stavem všech dostupných služeb. Spodní lišta ukazuje počet služeb k prověření i během pauzy. Příkazy běží v kontextu jedné instance. Filtr služeb nikdy nedoplňuje chybějící cíl zásahu.

Příkazy, volby i provozní výstup terminálu jsou anglicky, aby nápověda, doplňování a postupy pro správce používaly jedinou syntaxi. Dřívější české názvy již terminál nepřijímá. Příkaz `history` ukazuje zadávané příkazy, `operations` evidované zásahy. Správce zadává cíl služby. Orchestrátor ověřuje plán a zajišťuje jeho provedení. Pro agenta lze zobrazit stav a zprávy, kontrola Patch prochází přes Orchestrátor. Příkazy `status`, `services`, `health` a spodní lišta vycházejí ze stejného stavu služeb. Dokončení pokynu a připravenost služby se vyhodnocují odděleně. Stručný `verify` vypíše hlavně nedořešené kroky, úplný rozpis je dostupný pod `operations <id>`.

## 0.6.3 · Výchozí pracovní plocha

Správce po přihlášení vidí stav všech dostupných služeb a výpis změn v jedné instanci. Výběr v ovládacím panelu nastaví filtr a cíl správy. Přímo z konzole nebo z detailu otevře správce stejný náhled. Příkaz vyžaduje výslovné potvrzení. Konzole uchovává zprávy jen v paměti relace. Trvalé výsledky vzdálených zásahů spravuje Orchestrátor. Kořenem navigace je provozní konzole. Pod ní je přehled přihlášené instance, odkud vedou cesty k herním serverům, společným službám a infrastruktuře. Logo a Alt+Home otevírají konzoli. Přehled instance otevřete přes její název. Každé okno nadále pracuje s jedinou instancí.

## 0.6.3 · Příkaz a provoz mají samostatný výsledek

Potvrzení agenta dokládá, že příkaz proběhl. Odpověď CT a registrace Map mohou přijít později. Proto se rozsah vzdálené kontroly ukládá před odesláním příkazu a výsledek po ověření na hostiteli. Ztracený výsledek příkazu nelze nahradit zdravou telemetrií. Nedostupný seznam registrací se liší od čerstvého prázdného seznamu. Změna identity zabrání přiřazení výsledku jinému procesu. Stav v historii se dodatečně nepřepočítává podle dnešního stavu serveru.

## 0.6.2 · Ovládání v kontextu jedné služby

Vstup **Spravovat** zůstává na stejném místě ve všech kartách. Problém v přehledu má nejvýše jeden zvýrazněný další krok. Přechod z Mapy na World neodesílá příkaz. Panel odliší službu, které je zásah určen, od dalších služeb zahrnutých do náhledu dopadu. Také rychlá akce otevře kontrolu před potvrzením. Řazení a hledání zůstávají v celém přehledu, přepínač v detailu má vlastní filtr.

## 0.6.1 · Obnova jen pro ověřený zastavený proces

Ztráta odpovědi CT nemusí znamenat pád procesu. Automatika proto smí pouze spustit ověřený zastavený kontejner. Vyžaduje výslovný souhlas a opakovaná měření. Údržba dočasně pozastaví spouštění. Přijaté ruční zastavení vypne obnovu i při následném výpadku, aby se pokyn správce automaticky nezvrátil. Spouštění Map čeká na jejich World. Politiku řídí hostitel, agent nadále provádí jen jednotlivé kroky.

## 0.6.0 · Jedna aktivní operace na instanci

Přerušení Worldu může ovlivnit několik Map. Rezervace celé instance brání kolizi samostatných zásahů. Operace do dalších instancí zůstávají nezávislé. Po výpadku je bezpečnější zablokovat nový zásah a vyžádat kontrolu než opakovat restart. Výsledek proto dohledáváme podle stejného ID v původním deníku. [Ruční uvolnění](REMOTE-CONTROL.md) zachová neověřený výsledek i auditní záznam.

Souhlas s ovládáním musí dát nastavení hostitele, agent i oprávnění role. Observer zůstává oddělený. Základní profil a starší klienti tak i po aktualizaci zachovávají dohled.

## 1. Desktop v C# a Avalonii

**Rozhodnutí.** 4OpenAdmin používá .NET 10 a Avalonii. Pro nový vývoj správy služeb používáme tento projekt. Dřívější varianty Happy slouží při dohledávání původních funkcí a kompatibility.

**Důvod a ověření.** Správce má zůstat v jednom grafickém prostředí od přihlášení po výsledek zásahu. Přihlášení, MFA i chyby se zobrazují v aplikaci. Při změnách použijte [vizuální pravidla 4Open](../src/4OpenAdmin.Avalonia/STYLE.md) a ověřte malé okno, klávesnici i skutečný obsah hlášek. Konzole má vlastní přihlašovací tok.

## 2. Důvěryhodné prostředí a osobní účet

**Rozhodnutí.** Aplikace načítá povolené profily, kontroluje identitu serveru a následně žádá přihlašovací údaje. Při nedostupnosti vybraného prostředí se sama nepřepne do jiného. Čtení, povolené změny a události sdílejí jednu osobní relaci.

**Důvod a ověření.** Správce nemusí ručně zadávat IP ani sdílet účet. Zásah je přiřazen konkrétnímu operátorovi. Ověřte chybný profil, nedostupný server, účet pouze se čtením a odebrání oprávnění. Skrytí tlačítka v UI samo o sobě nezajišťuje ochranu. Rozsah akcí a skupin kontroluje hostitel. Viz [Discovery](../DISCOVERY.md) a [testy oprávnění](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/PolicyTests.cs).

## 3. Typované kontrakty a oddělená data správy

**Rozhodnutí.** Desktop používá klientskou knihovnu a [kontrakty v2](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Contracts/). SignalR přenáší dotazy, odpovědi a události. OpenIddict zajišťuje vydávání a ověřování tokenů. Wolverine směruje příkazy k lokálním handlerům. Databáze správy je oddělená od herní databáze.

**Důvod a ověření.** Uživatelské rozhraní může používat testovací relaci bez herních serverů. Hostitel soustřeďuje pravidla zápisu a audit. Při rozšiřování ověřte dostupnost funkcí na starším hostiteli. Vstupy do SQL předávejte jako parametry. [Testy přihlášení](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/SqlServerTests.cs) kontrolují typ parametru a chování instalované procedury při speciálních znacích.

## 4. Výpadek monitoringu má vlastní stav

**Rozhodnutí.** Provozní stav služby vychází z procesu, spojení, stáří odpovědi a známých problémů. Při přerušení přenosu z Orchestratoru se zachová poslední výběr, aktuální počty se skryjí a zásahy se zablokují. Chybějící měření v grafu vytvoří mezeru.

**Důvod a ověření.** Správce musí odlišit nedostupný dohled od havárie služby. Zastavený proces s vypnutým restartem sám o sobě není výpadkem. Ověřte ztrátu a obnovení spojení, zprávu ze staré generace a skutečnou hodnotu nula hráčů. Viz [testy monitoringu](../tests/4OpenAdmin.Client.Tests/ServiceMonitoringTests.cs).

## 5. Zásah vyžaduje náhled, potvrzení a dohledatelný výsledek

**Rozhodnutí.** Před potvrzením ukázat konkrétní službu, skupinu a vedlejší účinky. Po ztrátě odpovědi dohledat výsledek podle původního ID operace. Automatické opakování řídicího příkazu je nepřípustné.

**Důvod a ověření.** Příkaz mohl proběhnout i bez doručené odpovědi. Při částečném výsledku je třeba vyhodnotit jednotlivé kroky. Oprava uložení restartu zachová stávající hodnotu, včetně vypnutého restartu. Pokud už někdo nastavení uložil, oprava nesmí hodnotu přepnout. Viz [testy klienta](../tests/4OpenAdmin.Avalonia.Tests/ServicePresentationTests.cs) a [serverových plánů](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/ServicePlanTests.cs).

## 6. Problém patří na přehled služeb

**Rozhodnutí.** Nejzávažnější aktuální problém a doporučený krok zůstávají viditelné i mimo filtr. Řádek ukazuje stručný důvod. Technické podrobnosti patří do detailu. Zvoneček eviduje události a přečtení, Operace uchovávají výsledky zásahů.

**Důvod a ověření.** Přečtením upozornění se závada neodstraní. Ověřte, že se správce dostane z hlášky na správný cíl bez odeslání příkazu a po návratu má zachovaný filtr. Počty výpadků a položek k řešení se mohou překrývat. Viz [testy hlášek](../tests/4OpenAdmin.Avalonia.Tests/ServiceAlertTests.cs).

## 7. Doporučení o závislostech jsou poradní

**Rozhodnutí.** V preview.9 slouží topologie k vysvětlení vazeb a dopadů. Doporučení sama nemění AutoStart, nevynucují údržbu a nespouštějí řetězec akcí. Stávající kontroly plánů zásahů zůstávají v platnosti.

**Důvod a ověření.** Spojení Mapy s Orchestratorem nedokládá její registraci ve Worldu. Chybějící důkaz označte jako neověřený. Automatické řízení podle závislostí vyžaduje samostatné rozhodnutí a důkazy popsané v [plánu vývoje](ROADMAP.md).

## 8. Priorita výpadku a aktuálnost dopadu v 0.2.2

Při souběhu přerušeného spojení a neuloženého restartu má přednost spojení. Po jeho obnovení zůstane oprava viditelná, dokud ji nepotvrdí stav služby. Otevření upozornění znamená „Vzato na vědomí“ v této relaci. Hromadné přečtení mění jen počet nepřečtených zpráv.

Běžné kolísání počtu hráčů nemění identitu procesu ani pořadí cílů. Nové potvrzení vyžaduje přechod z nuly na aktivní hráče nebo ztráta známého počtu. Neznámý údaj se zobrazuje pomlčkou. Ověření pokrývají [testy dopadu](../tests/4OpenAdmin.Client.Tests/ReliabilityTests.cs), [desktopu](../tests/4OpenAdmin.Avalonia.Tests/ReliabilityTests.cs) a [serverových plánů](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/ServicePlanTests.cs).

## 9. Registrace Mapy v 0.2.3

**Rozhodnutí.** Používáme úplný seznam z Worldu. Pro upozornění na konkrétní Mapu musí být její vazba na World jednoznačná. Výpadek měření nezavírá incident. Upozornění nespouští žádnou operaci.

**Důvod a ověření.** I při shodě celkových počtů může být registrovaná jiná instance. Nula hráčů je platné měření. Přesný [formát a platnost hlášení](ARCHITECTURE.md#registrace-mapy-ve-worldu) umožňují postupnou aktualizaci bez změny TMap.Server a databáze.

## 10. Společné služby a hranice správy v 0.2.4

Login a Patch mohou mít připojené klienty ještě před přihlášením postavy. Proto používají počet spojení a stejnou ochranu náhledu jako počet hráčů u Mapy. Režim měření je součástí ověření plánu. Skupina 0 se nenabízí pro vyhledávání předmětů ani herní oznámení. Orchestrator nemůže tímto rozhraním zastavit sám sebe.

Při opakovaném testu převzetí končícího procesu na Linuxu vyvolalo čtení návratového kódu u převzatého procesu výjimku. Po potvrzení ukončení se stav uloží i při nedostupném kódu. Ověření identity procesu a nastavení restartu zůstává zachované.

## 11. Přejmenování správce v 0.3.0

Produkt se jmenuje **4OpenOrchestrator**, v rozhraní se zobrazuje **Orchestrator**. Projekty a jmenné prostory mají předponu `FourOpen.Orchestrator`, protože identifikátor v C# nemůže začínat číslicí. Knihovny používající nové kontrakty vyžadují nové sestavení.

Síťové API zůstává na verzi v2. Přístupové tokeny, chráněné údaje MFA, certifikáty a svazky Dockeru používají své původní identifikátory. Přechod pokrývá [test načtení dříve uloženého druhého faktoru](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/OperatorSecurityTests.cs). [Postup aktualizace](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) uvádí nové názvy spustitelných souborů a filtrů OpenTelemetry.

## 12. Nezávislé snímky a podporované akce v 0.3.2

Kontrola oprávnění k odběru zůstává u každé rozesílané dávky. Sběr dat pokračuje i v době, kdy databáze nebo SignalR neodpovídá. Při výpadku ověření práv se snímek neodešle. Před prvním měřením čeká sběrač na připravenost řídicí fronty. Příkazy si zachovávají okamžité odmítnutí při nedostupné frontě.

Fronta pro přenos mezi sběračem a odesílatelem má jedno místo. Nemusíme přehrávat zastaralá měření. Vynechaná změna služby nebo nastavení vyvolá vyžádání celého snímku. Potvrzení zásahu se stále dohledává podle ID operace v databázi. [Testy snímků](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/SnapshotTests.cs) porovnávají řazení změn s pravidly 0.3.1 a ověřují chování při výpadku odběratele.

Služby mají oddělený zdroj stavu procesu, ovladač a nabídku akcí. Příkladem je Patch na agentovi, kde známe stav kontejneru bez možnosti proces ovládat. Desktop při zobrazení i potvrzení respektuje podporované akce, skupinu a práva účtu. Orchestrator tato pravidla uplatňuje samostatně. U starších zpráv bez vazby odvodí klient původní možnosti z režimu služby.

## 13. Náhled používá kopii stavu v 0.3.3

Předchozí výpočet četl stav místního procesu a identitu ve dvou samostatných voláních. Při souběžném ukončení procesu se mohly údaje vztahovat k různým okamžikům. Místní ovladač nyní získá obě hodnoty pod jedním zámkem. Kontrola vlastnictví konkrétního procesu při zastavení zůstává zachována.

Sestavení náhledu probíhá nad kopií stavu. Poslední porovnání a zahájení zásahu nadále patří do jednoho kroku řídicí fronty. Výpočet z 0.3.2 zůstává pouze v testovacím projektu pro porovnání výsledků. V produkci je jediný plánovač a jedna cesta k provedení zásahu. Rozhraní pro desktop a formát uložených plánů se nemění.

## 14. Trvalé rezervace a jediný vykonavatel v 0.4.0

Automatický start nesmí předběhnout potvrzený příkaz. Rezervace patří dvojici operátor a operace. Místní World při zastavení chrání i členy skupiny se změnou pravidla restartu. Kontejner využívá sdílenou kapacitu pomocné služby. Při neurčitém výsledku zůstávají rezervace do ruční kontroly. Stav běžícího procesu sám o sobě nedokazuje výsledek příkazu. Uvolnění smí provést místní správce a původní výsledek zůstane v historii. Pro vzdálené zásahy je ještě potřeba deník na uzlu.

## 15. Neopakovat měření po ztrátě výsledku v 0.4.1

První použití deníku ověřuje pouze stav Patch. Opakováním měření by vznikl nový údaj, který nevypovídá o původním okamžiku. Po ztrátě odpovědi proto dohledáváme výsledek původního kroku. Pravidelné hlášení zůstává dostupné i agentům bez deníku. Vzdálené změny procesu budou vyžadovat samostatnou autorizaci, náhled, rezervaci a kontrolu konkrétní instance.

## 16. Oddělit hlášení, historii a žádost o kontrolu v 0.4.2

Čtení historie zahrnuje i kontroly jiných operátorů na témže uzlu. Vyžaduje samostatné oprávnění `agents.read` spolu se čtením služeb a přístupem ke skupině 0. Novou kontrolu mohou vyžádat jen držitelé dalšího práva `agents.probe`. Orchestrator znovu ověří oprávnění při každém volání. Spojení s agentem zůstává na serveru.

Aktuální stav procesu se řídí pravidelným hlášením. Výsledek jednorázového měření má vlastní čas a historii. Při ztrátě potvrzení klient hledá původní ID. Po třech dokončených dotazech bez shody nabídne ruční dohledání. Chybějící potvrzení nedokazuje, že požadavek nebyl přijat. Nová žádost vždy vyžaduje kliknutí správce.

## 17. Při výměně certifikátu zachovat vazbu na deník v 0.4.3

V 0.4.2 zvýšilo i opakované schválení téhož otisku revizi. Při nové revizi mohl být jiný deník bez dalšího přijat jako první. Od 0.4.3 je opakované schválení stejného otisku beze změny. Plánovaná výměna vyžaduje shodu se starým otiskem a zachová známou identitu deníku. Během výměny nepovolujeme překryv dvou certifikátů. Počítáme s krátkým přerušením hlášení a novou relací.

Při podezření na kompromitaci má přednost odvolání. To lze provést i během měření a před novým schválením vyžaduje nezávislou kontrolu úložiště. Identita deníku sama nedokáže zjistit návrat ke starší kopii téhož souboru.

## 18. Jedno okno pro jednu instanci v 0.5.0

Při souběžné práci se dvěma agenty otevírá správce dvě okna pod svým účtem. V každém je pevně zvolená instance, takže se při obnově spojení nemůže změnit cíl kontroly. Výběr patří do přihlášení v Avalonii. Veřejný název je **Instance**, protokol a konfigurace zachovávají `NodeId`. Názvy z místního profilu slouží k výběru před přihlášením. Server vždy rozhoduje o přístupu. Původní instalace bez seznamu ponechávají globální správu a jednu relaci na účet.

## 19. Trvalá registrace služeb od 0.5.1

Původní číslo trasy Patch nestačí k identifikaci více služeb v jedné instalaci. Ponecháváme GUID instance z profilu a samostatná GUID služeb přiděluje Orchestrator. Dvě instance mohou používat stejná místní čísla. U odvolané instance zůstává chráněná trasa Patch a dřívější historie. Při nejednoznačných vazbách musí správce nejprve ověřit původní konfiguraci. Stav procesu a kontrola služby jsou nezávislé na registraci. Registrované služby bez měření proto nevstupují do počtu výpadků.

## 20. Nezávislé zdroje stavu služby od 0.5.2

Agent čte lokální proces přes observer. Orchestrator zjišťuje odpověď CT a registraci Mapy ve Worldu. Každý zdroj má vlastní platnost. Nedostupný observer proto nesmí vyvolat hlášení o zastavení a samotný běh procesu nestačí k potvrzení registrace. Přiřazení kanálu CT je výslovné, protože různé instance mohou používat stejná místní čísla. Agent nedostává přístup k Docker socketu ani příkazy ke změnám procesů. Ruční kontrola s trvalým deníkem zůstává vyhrazena pro Patch.

## 21. Oddělit provoz instance a infrastrukturu v 0.5.5

Po přihlášení správce potřebuje vidět také společné služby a případné problémy dalších herních serverů. Ve verzi 0.5.5 proto začínal na instanci. Od 0.6.3 je nad ní provozní konzole. Herní server a infrastruktura mají společné ovládání a stejný kořen. Návrat obnoví výběr v téže relaci. Přístup kontroluje Orchestrátor i při přechodu z historie.

Inventář se mění pomaleji než krátkodobé systémové čítače. Oddělené dotazy umožňují časté čtení měření bez opakovaného načítání registru. Starší klient může dál používat společný snímek. Starší hostitel s podporou `GetInstance` poskytne data pro oba pohledy jediným typem dotazu. Agent 0.5.4 používá stejný protokol.

## 22. Oddělit umístění služby a návrat v 0.5.6

Cestu určuje příslušnost služby k serveru nebo ke společným službám. Historie okna si pamatuje skutečný vstup do detailu. Název serveru může správce změnit. Pro výběr služby proto kontrolujeme ID, skupinu, typ, číslo služby a identitu agenta. Ztracený cíl vyžaduje nový výběr. Obnova historie nikdy nepotvrzuje zásah.

Čísla kanálů se mezi servery opakují. Stav problému proto vážeme na dvojici skupiny a čísla kanálu. Aktivní stav vychází z aktuálního hlášení a úplné registrace mapových služeb. Přečtení zprávy mění pouze stav upozornění.
