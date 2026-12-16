# Vzdálená správa služeb · 4OpenAdmin 0.6.3

V jednom okně 4OpenAdmin ovládáte jednu [instanci](INSTANCES.md). Můžete spustit, zastavit nebo restartovat existující kontejner Login, Patch, TLog, World nebo jednotlivé Mapy. V základní konfiguraci zůstává zapnutý jen dohled. Automatickou obnovu jednotlivých služeb řídí Orchestrátor. Nastavení AutoStartu na hostiteli, restartovací pravidla Dockeru a nastavení CT se nemění.

## Práce správce

1. V [provozní konzoli](DOMAINS.md) zkontrolujte název instance vpravo nahoře. V levém ovládacím panelu vyberte službu. Ve výpisu uvidíte její události. Podrobnosti, výkon a závislosti najdete přes **Detail služby**. Zpět k výpisu se dostanete přes F12.
2. Vedle názvu služby na konzoli nebo v detailu zvolte **Spravovat**. V pravém panelu vyberte změnu provozního režimu nebo ruční zásah. Zkratky **Spustit** a **Ukončit údržbu** na přehledu otevřou stejný náhled. **Otevřít herní svět** pouze změní zobrazenou službu.
3. Zkontrolujte skupinu a přesný cíl příkazu, dotčené služby a čas měření. Pomlčka znamená neznámou hodnotu. Další řádky dopadu zobrazíte posunem. Esc se vrátí o krok, **Zrušit** zavře náhled. Změnu provede až výslovné potvrzení. Náhled platí nejvýše 30 sekund. Pokud čas vyprší, počet hráčů či spojení vzroste z nuly nebo se známý počet stane neznámým, použijte **Obnovit náhled** a znovu ho zkontrolujte. Změna identity procesu nebo odebrání přístupu náhled zruší.
4. Na konzoli sledujte stav zásahu pod výpisem. Tlačítkem **Průběh** rozbalíte podrobnosti. Při zásahu z detailu se panel otevře automaticky. V panelu **Průběh zásahu** sledujte přijetí, provedení a jednotlivé kontroly. Panel lze skrýt klávesou Esc, přejít na jinou službu a vrátit se přes **Průběh**. **Detail zásahu** otevře záznam původního příkazu. Po 15 sekundách čekání se průběh objeví ve zvonečku. Výsledek aktualizuje stejnou položku.

V detailu lze levý seznam omezit na **K řešení**. V okně užším než 1 060 bodů ho otevřete přes **Služby** v horní cestě. Pro řazení, seskupování a topologii použijte na konzoli **Přehled služeb**. Klávesy Ctrl+F zaměří hledání v aktuálním pohledu.

## Co ověřuje Orchestrátor od 0.6.3

Po provedení vzdáleného příkazu sleduje Orchestrátor službu přibližně minutu. Výsledek může být znám dříve. Ověření pokračuje i po zavření klienta. Při dalším přihlášení se stejným účtem ke stejné instanci klient dohledá nedokončené zásahy podle uložených ID. Starší historie může obsahovat pouze výsledek příkazu.

| Výsledek | Význam a další postup |
|---|---|
| **V provozu** | Agent potvrdil nový proces, služba odpověděla přes nové spojení CT a prošly kontroly registrací podle druhu služby. Herní přihlášení se tím netestuje. |
| **Proces běží** | CT není pro službu nastavené. Agent ověřil běh procesu. Dostupnost ověřte samostatně. |
| **Zastaveno** | Agent potvrdil zastavený proces odpovídající výsledku příkazu. |
| **Omezený provoz** | Služba odpovídá, v aktuálním seznamu Worldu chybí očekávaná nová registrace. Zvolte **Zobrazit závislosti** a zkontrolujte uvedenou Mapu. |
| **Provoz neověřen** | Příkaz se provedl, ale podklady nestačí k ověření. Zkontrolujte poslední měření, spojení a identitu služby. |
| **Vyžaduje kontrolu** | Samotný výsledek příkazu je nejistý a instance zůstává rezervovaná. Postupujte podle pokynů pro ruční ověření níže. Přečtení oznámení rezervaci neuvolní. |

U Login, Patch a TLog stačí po spuštění nebo restartu vedle procesu čerstvá odpověď CT. U Mapy se ověřuje také registrace ve Worldu stejné skupiny. Při zásahu do Worldu se očekávané Mapy zaznamenají před odesláním pokynu. Zastavené Mapy a Mapy se známou aktivní údržbou se vynechají. Při chybějícím seznamu nelze rozhodnout, která registrace chybí. Historie zachová stav v okamžiku kontroly i po pozdějším zotavení. Ve filtru **Vyžaduje kontrolu** najdete také záznamy o omezeném a neověřeném provozu.

Pro spuštění a restart Mapy musí běžet příslušný World. Přerušení Worldu může ovlivnit celou skupinu. V náhledu uvidíte také závislé Mapy, příkaz dostane jen World. Chcete-li službu zastavit, musí agent znát její běžící proces. Při chybném spojení ověřte také deník a čas posledního hlášení.

## Automatická obnova a údržba

V panelu **Spravovat** najdete v části **Provozní režim** nastavení automatické obnovy a údržby. Každá změna má náhled s instancí, skupinou a službou. Potvrzením se zapíše nové nastavení a jeho historie do databáze Orchestrátoru. Provozní pravidla fungují i po zavření 4OpenAdmin.

| Volba | Důsledek |
|---|---|
| **Zapnout obnovu** | Po ověření zastavení se Orchestrátor pokusí službu spustit. Platí také pro právě zastavený kontejner. |
| **Vypnout obnovu** | Další spuštění musí potvrdit správce. Běžící služba pokračuje. |
| **Zahájit údržbu** | Automatická obnova se pozastaví. Ruční příkazy zůstávají dostupné. Údržba Worldu pozastaví také automatické spouštění Map jeho skupiny. |
| **Ukončit údržbu** | Obnova pokračuje u služeb, které ji mají zapnutou. |
| **Zastavit** | Už přijetí ručního pokynu v 4OpenAdmin vypne obnovu vybrané služby, také během údržby. Pokud se zastavení nezdaří, obnovu znovu zapněte podle potřeby. |

**Příklad spuštění serveru.** U zastaveného Worldu zahajte údržbu. Zapněte obnovu pro World a každou Mapu, kterou chcete provozovat. Po ukončení údržby se spustí nejdřív World. Mapa čeká na běžící World ve stejné skupině. Při nastaveném CT potřebuje i odpověď z aktuálního spojení starou nejvýše pět sekund. Bez CT se ověřuje proces. Ostatní služby jako Login, Patch a TLog lze nastavit nezávisle. Operace jedné instance běží postupně.

**Plánovaná odstávka.** Před zásahem mimo 4OpenAdmin zahajte údržbu. Ruční zastavení přímo v Dockeru může Orchestrátor vyhodnotit jako výpadek. Po skončení údržby zkontrolujte účinné nastavení obnovy i samostatnou restartovací politiku Dockeru. Pro předvídatelný provoz ponechte jen jednoho správce automatického spouštění. Údržba používá ruční začátek a konec.

**Ochrana proti opakovaným pádům.** Orchestrátor čeká na nezávislá hlášení o stejném zastaveném procesu po dobu alespoň pěti sekund. Při změně identity, přerušení hlášení nebo rozporu s živým spojením čeká na nové ověření. Po přijetí automatického spuštění dodrží odstup 15 sekund, po dalším nejméně minutu a po třetím nejméně deset minut. Po deseti minutách od posledního pokusu začne nová řada. Lhůta se ukládá i přes restart hostitele. V detailu služby se zobrazuje důvod čekání a nejbližší další pokus.

Když služba běží a pouze přestane odpovídat, automatika ji nezastaví. V historii vlastních zásahů rozlišíte **Nastavení obnovy**, **Údržbu** a **Automatickou obnovu**. Automatická spuštění se zaznamenávají u operátora, který obnovu povolil. Po změně identity agenta, revize inventáře nebo bezpečnostních údajů operátora ověřte službu a obnovu vypněte a opět zapněte. Odebrání oprávnění blokuje další automatické spuštění. Po vrácení oprávnění může platné nastavení pokračovat.

### Konzole a API

V konzoli V2 použijte `services` a vyberte číselné ID ze zvolené instance. Příkazy `start ID`, `stop ID` a `restart ID` vytvoří náhled. Po kontrole použijte `confirm PLAN_GUID` a poznamenejte si vypsané OperationId. Výsledek získáte přes `operation GUID`, `report GUID` nebo `history ID`. Pro jednorázové načtení průběhu zadejte `progress GUID`. Pole `CommandState` popisuje příkaz, `Verification` obsahuje uložené kontroly a `Reserved` oznamuje známou rezervaci. Při přerušení spojení hledejte původní operaci podle ID.

Příkazy `recovery ID on`, `recovery ID off`, `maintenance ID on` a `maintenance ID off` také vyžadují `confirm PLAN_GUID`. V API použijte `ServiceActionQuery` s akcí `Recovery` nebo `Maintenance` a povinnou hodnotou `Enabled`. Pole `Service.Automation` nese hodnoty `Recovery`, `Maintenance`, revizi a případný důvod čekání. Automatické spuštění je v historii pod `AutoRecovery`, v uloženém plánu pod `Start` s příznakem `Automatic`.

Knihovna 4OpenAdmin.Client nabízí na jednom přihlášeném spojení `IServiceManagement.ControlTarget`, `SupportsServicePlans`, `PreviewServiceActionAsync`, `ExecuteServiceActionAsync`, `GetServiceActionReportAsync` a `IServiceHistory.ListMyServiceActionsAsync`. Při potvrzení vytvořte jedno OperationId, uložte ho před odesláním a pro dohledání ho zachovejte. Výsledek a historie jsou omezené na vlastní operace v povolených skupinách vybrané instance.

## Nasazení

**Přechod na 0.6.3 vyžaduje aktualizaci databáze správy.** Příkaz `--init-db` doplní tabulku `AgentVerifications` v SQLite nebo SQL Serveru. Herní databáze se nemění. Při aktualizaci již zprovozněné instance zachovejte nastavení přístupu. Kroky pro povolení řízení a instalaci agenta se týkají nových instalací.

1. Dokončete rozpracované zásahy. Zastavte Orchestrátor. Zálohujte databázi správy, konfiguraci, klíče, certifikáty a svazek deníku každého agenta. Zachovejte původní identity. Použijte 4OpenAdmin a 4OpenOrchestrator 0.6.3. Stávající 4OpenAgent 0.6.1 zůstává kompatibilní. Před spuštěním hostitele proveďte inicializaci se stejným připojením k databázi správy.
2. V konfiguraci hostitele ponechte [registr instancí](INSTANCES.md) v `Agents:Nodes` včetně registrací služeb a mTLS. Pro požadovanou položku zapněte `EnableControl`. Příklad pro první položku a roli 1 používá proměnné prostředí.

```sh
export Agents__Nodes__0__EnableControl=true
export Permissions__1=services.read,agents.read,agents.probe,agents.control,operations.read.own,services.start,services.stop
dotnet FourOpen.Orchestrator.Host.dll --init-db
```

3. Pro automatickou obnovu a údržbu nastavte navíc u konkrétní instance `Agents__Nodes__0__EnableAutomation=true` a do výčtu oprávnění role 1 nebo 2 přidejte `agents.automation`. Zachovejte `agents.control`, `services.start` a oprávnění ke čtení. Samotné povolení funkce nespustí žádnou službu. Nové pravidlo povoluje správce zvlášť pro každou registraci. Klient 0.6.0 na instanci s aktivním `EnableAutomation` získá pouze dohled. Před spuštěním proveďte `--init-db` také při přechodu z 0.6.0. Inicializace do databáze správy doplní tabulky `AgentOperations`, `AgentOperationTargets`, `AgentServicePolicies` a `AgentVerifications`. Spusťte hostitele se stejnou konfigurací. Ověřte schválený otisk klientského certifikátu pro každou instanci.
4. Na stroji instance připravte [proměnné prostředí a identitu agenta](../../../Servers/4OpenAgent/README.md). Nastavte `PATCH_PROJECT` na přesný název místního projektu s herními kontejnery. Výchozí hodnota je `4open`. Ve složce `Servers/4OpenAgent` použijte oba soubory Compose.

```sh
docker compose -f compose.yaml -f compose.control.yaml up -d --build
```

5. Přihlaste se znovu do 4OpenAdmin. V testovací instanci ověřte náhled a změnu stavu jedné služby, v druhé instanci ověřte nezměněný stav. Před nasazením ověřte přes VPN i odezvu skutečných herních služeb.

**Oprávnění.** Seznam `Permissions` pro roli nahrazuje výchozí výběr práv. Při úpravě zachovejte další potřebná oprávnění. Pouze role 1 a 2 mohou dostat výslovný souhlas `agents.control`. Potřebují také právo číst služby, agenta a vlastní operace, přístup k instanci, skupině 0 a skupině cíle. Start vyžaduje `services.start`, Stop vyžaduje `services.stop`, Restart vyžaduje obě. Právo `agents.probe` je samostatné a slouží ke kontrole Patch. Omezení pro účet a roli se kombinují průnikem.

**Oddělení procesů.** Soubor `compose.control.yaml` zapíná `Agent__EnableControl=true` a přidá místní službu `controller` bez sítě. Přes vlastní unixový socket připouští jen tři akce s číselnou adresou, identitou procesu a lhůtou pro zahájení. Observer zůstává oddělený. Obě pomocné služby mají přístup k Docker API a musí být důvěryhodné i při připojení socketu s příznakem `ro`. Agent nemá Docker socket. Pro každou instanci používejte samostatný projekt a deník. Synchronizujte hodiny hostitele a agenta.

## Co se děje při výpadku

Orchestrátor sváže náhled s relací operátora, registrací, agentem, revizí a identitou procesu. Přijetí uloží do databáze. Pro jednu instanci může být aktivní jediný zásah. Před odesláním ještě jednou vyhodnotí podmínky a trvale zapíše zahájení. Lhůta pro zahájení je nejvýše 15 sekund od potvrzení a končí nejpozději s platností náhledu.

Agent přijatý krok zapíše do SQLite před změnou procesu. Ověří lokální měření. Pomocná služba zkontroluje jméno, štítky a identitu kontejneru, provede akci na jeho plném ID a ověří nový stav. Stop a Restart čekají na korektní ukončení bez vynuceného zabití. Po přerušení může změna v Dockeru stále probíhat.

Pokud se odpověď ztratí, hostitel čte výsledek stejného kroku z původního deníku. Příkaz znovu neposílá. Při nejasném výsledku zůstane rezervace instance aktivní. Stav `Unknown` je důvodem k ověření, zda zásah ještě probíhá. Chybějící záznam nedokazuje, že ke změně nedošlo.

### Ruční vyřešení rezervace

1. Ověřte aktuální kontejner, jeho čas spuštění a záznamy Dockeru, agenta a Orchestrátoru. Po obnovení spojení nechte hostitele načíst výsledek. Nikdy nemažte deník kvůli odblokování.
2. Pokud výsledek nelze dohledat, zajistěte, že žádný krok na stroji stále neběží. Zastavte hostitele a použijte jeho obvyklé nastavení databáze a stavového adresáře. První příkaz zobrazí i místní rezervace. U vzdálené vyberte řádek začínající `agent`.
3. Pouze po ověření skutečného stavu a nejdříve 90 sekund od přijetí uvolněte konkrétní rezervaci. Původní výsledek zůstane neověřený s důvodem `ManuallyReviewed`. Uvolnění se zaznamená do auditu.

```sh
dotnet FourOpen.Orchestrator.Host.dll --list-reservations
dotnet FourOpen.Orchestrator.Host.dll --release-agent-reservation NODE_ID OPERATOR_ID OPERATION_ID
```

Při návratu k samotnému dohledu nejprve vyřešte všechny aktivní zásahy a vypněte u služeb obnovu. Přepnutí konfigurace samo o sobě uložená pravidla nesmaže. Vypněte `EnableAutomation`. Vypněte `EnableControl` u příslušné instance, znovu spusťte hostitele a na stroji agenta zastavte a odeberte službu `controller` z obou souborů Compose. Obnovte agenta ze samotného `compose.yaml`. Zachovejte svazek `journal` a databázi historie.
