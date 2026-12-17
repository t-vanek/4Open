# 4Open · Návrh distribuované správy

**Návrh k projednání · revize 0.2**

Revize 0.2 zavádí Docker pro serverové komponenty, deklarativní YAML pro popis infrastruktury a přímé vykonávání přes Docker Engine API. Dokument popisuje cílovou architekturu. Podklady ke stávajícímu kódu jsou v kapitole 13.

> Na serveru s Dockerem správce nasadí jedinou sadu 4OpenAgenta. První Agent umí založit prostředí s Orchestrátorem. Další uzly se k němu připojí. Všechny zásahy na strojích provádějí Agenti, včetně zásahů na stroji samotného Orchestrátoru.

### Dohodnuté rozdělení odpovědností

| Komponenta | Za co odpovídá |
|---|---|
| 4OpenAdmin | Správce vybírá cíle, kontroluje dopad, potvrzuje plán a sleduje výsledek. Zavření konzole nezastaví přijatou operaci. |
| 4OpenOrchestrator | Porovnává požadovaný stav s inventářem, rozhoduje o oprávněních, závislostech a pořadí kroků. Ukládá plán, audit a výsledek ověření. |
| 4OpenAgent | Provádí schválené kroky přes místní Docker API, vede trvalý deník a zprostředkovává veškerou správu herních služeb. |
| 4Open.Communication | Zajišťuje identity spojení, relace, verze zpráv, vyhledání cíle, doručování a diagnostiku. Pravidla správy určuje Orchestrátor. |
| Herní služby | Vlastní herní stav. Ověřují podmínky herních příkazů a vykonávají je ve své frontě zpracování. |

### Rozsah první etapy a další vývoj

**První etapa** zahrnuje založení správy, hybridní registraci a nasazení Login, Patch, Log, World a Map nad připravenými herními databázemi. Převádí administrativní CT přes Agenta do společného frameworku. Stávající MW a protokol původního klienta zůstanou funkční.

**Cílový rozsah** zahrnuje také správu databázových kontejnerů, zálohy, aktualizace samotné správy, 4Open-Web a následnou náhradu protokolu mezi Mapou a Worldem (MW). Otevřená zůstává volba databáze správy a formátu společného vydání.

### První ověřitelný výsledek

Připojit Agenta bez herních služeb, zobrazit prázdný uzel v Adminu a prokázat, že nově zjištěná služba zůstává až do schválení pouze v inventáři.

## 2. Cesty komunikace

Správa a herní provoz používají společné knihovny, ale mají vlastní spojení, fronty a pravidla. V příkladu běží Orchestrátor a první Agent na stejném stroji. Také lokální službu Orchestrátor spravuje výhradně přes něj.

```mermaid
flowchart TB
    Admin[4OpenAdmin] <-->|Správa| O[4OpenOrchestrator]
    O <-->|mTLS| A[Agent 01]
    O <-->|mTLS| B[Agent 02]
    A <-->|Správa| W[World 01]
    B <-->|Správa| M[Map 02]
    W <-.->|Přímo přes MW, později Game Plane| M
```

**Control Plane** přenáší plány, příkazy, dotazy, výsledky, události a měření. Agent naváže odchozí spojení s Orchestrátorem. Služba s přímou podporou frameworku se připojí ke svému Agentovi. U starší služby naváže CT spojení Agent. Pro první implementaci navrhujeme SignalR přes WebSocket, mTLS mezi stroji a samostatnou relaci správce s MFA.

**Game Plane** propojí World a Map přímo. Existující spojení i obnova podle poslední důvěryhodné konfigurace musí fungovat při výpadku správy. Budoucí transport TCP s TLS a binární formát ověříme proti MW na stejných scénářích a zátěži.

### Hranice společného jádra

Jádro poskytne typované kontrakty s identifikátorem a verzí, identitu protistrany, dohodu schopností, korelaci odpovědí a omezené fronty. Herní kód nebude záviset na objektech SignalR. Testovací transport v paměti umožní simulovat výpadky a změny pořadí.

Telemetrie může nahradit starý vzorek novým. Při zahlcení logů se eviduje počet vynechaných záznamů. Příkazy s vedlejším účinkem vyžadují dohledatelný výsledek. Přenos instalačních balíčků probíhá odděleně, aby neblokoval správu.

### Jak se vybere příjemce

Přímý příkaz uvádí stabilní cíl. U skupinového příkazu Orchestrátor rozvine filtr na schválený seznam příjemců, rozdělí jej podle Agentů a vyhodnotí i částečný úspěch. Odběry událostí filtruje podle oprávnění. Adresování libovolné dostupné repliky je vhodné jen pro zaměnitelné služby.

Agent přijímá příkazy pouze pro vlastní přiřazení. Herní služba z adresáře dostane pouze povolené protistrany. Přístup k přímému hernímu spojení nedává oprávnění posílat administrativní příkazy.

## 3. Registrace, adresář a směrování

Orchestrátor vlastní schválenou topologii. Agent udržuje lokální seznam služeb a adresy jejich povolených závislostí. Detekce existujícího procesu sama o sobě nedává oprávnění k jeho správě.

| Záznam | Význam a pravidlo |
|---|---|
| EnvironmentId, InstanceId | Prostředí odděluje například produkci a test. Herní instance může zahrnovat více uzlů. Nové prostředí smí být prázdné. |
| NodeId, AgentId | Uzel je stroj, Agent je konkrétní instalace správce uzlu. Obnova nebo výměna identity vyžaduje ověřené převzetí. |
| ServiceId, GroupId | Služba má stabilní ID. Typ, skupina a číslo jsou unikátní v rámci instance. Přesun na jiný uzel zachová historii. |
| AssignmentRevision | Verze přiřazení služby k Agentovi. Změna ruší staré náhledy a brání použití příkazů pro předchozí umístění. |
| BootId, SessionId | Nové spuštění procesu a nové síťové spojení jsou odlišné události. Opožděné hlášení z uzavřené relace nesmí přepsat aktuální stav. |

### Hybridní registrace

1. Agent odešle inventář. Registr rozliší schválenou službu, neznámou instalaci a konflikt. Prázdný uzel je platný i bez Patch nebo Worldu.
2. Správce před převzetím ověří cestu nebo identitu kontejneru, verzi a cílovou instanci. Orchestrátor uloží přiřazení. Konflikt identity blokuje zásahy.
3. Agent ověří skutečnou identitu služby, dohodne podporované kontrakty a předá jí povolené závislosti. Ohlášené schopnosti nerozšiřují oprávnění.
4. Adresář pošle úplný snímek a dále číslované změny. Při mezeře v revizích Agent vyžádá nový snímek. Nové přiřazení vyžaduje spojení s Orchestrátorem.

### Příklad směrování

Pro Mapu 02 ve skupině 1 instance Europe vrátí registr službu S a Agenta B. World stejné skupiny běží u Agenta A. Při restartu dostane pokyn pouze B. Orchestrátor ověří návrat Mapy z hlášení obou Agentů. U hromadného zásahu uloží před potvrzením seznam cílů a vede výsledek pro každý zvlášť.

> Přesun začne odebráním starého oprávnění a ověřením zastavení původní služby. Je-li starý uzel nedostupný, aktivace nové kopie počká na prokazatelnou izolaci. Pouhá změna revize nezastaví běžící proces.

## 4. Docker na Linuxu a Windows

Všechny serverové komponenty 4Open poběží v linuxových kontejnerech. Patří sem i Agent, Orchestrátor a jejich pomocné služby. 4OpenAdmin zůstává desktopovou aplikací. Stejné vydání používá na obou systémech shodné obrazy pro danou architekturu procesoru.

| Hostitel | Navržený způsob provozu |
|---|---|
| Linux | Docker Engine s podporou Compose. Výchozí prostředí pro produkční ověření. |
| Windows pro vývoj | Docker Desktop v režimu linuxových kontejnerů s WSL 2 na podporované verzi Windows. Ověřit limity paměti virtuálního prostředí a publikované porty. |
| Windows Server | Linuxová virtuální mašina s Docker Engine. Pro správu 4Open je uzlem tato virtuální mašina. |

### Kdo vlastní který kontejner

**Docker Compose** spustí na každém uzlu pouze instalační sadu Agenta s pomocnými kontejnery pro čtení a řízení Dockeru. Správce ručně zavádí jedinou sadu. Compose zůstává vlastníkem těchto kontejnerů. Jejich aktualizaci provede samostatný místní postup mimo běžnou synchronizaci herních služeb.

**Agent** zakládá a mění Orchestrátor a přidělené herní služby prostřednictvím Docker Engine API. Pro stejný kontejner nesmí souběžně běžet správa přes Compose. U dosavadní instalace nejprve exportujeme konfiguraci, zachováme svazky a naplánujeme řízené předání každé služby s ověřením návratu.

### Sítě a trvalá data

Oddělit sítě správy, hry a databází. Publikovat jen potřebné porty pro klienty a správu. Lokální síť typu bridge nepřekračuje hranici hostitele. Přímé MW a komunikace Agentů s Orchestrátorem proto mezi uzly vyžadují směrovatelnou privátní síť nebo VPN, odpovídající TLS identity a pravidla firewallu.

Identity, deník, klíče, databázová data a soubory aktualizací ukládat do pojmenovaných svazků podle služby. Obnova z externí zálohy musí fungovat i při ztrátě celého hostitele. Přesun služby na jiný uzel vyžaduje samostatný přenos a kontrolu dat.

> Před nasazením ověřit platformu každého obrazu, včetně SQL Serveru. Pro první ověření navrhujeme linux/amd64. Stejná verze Dockeru sama o sobě nezaručuje dostupnost všech obrazů pro ARM.

## 5. První server a připojení dalších uzlů

Předpokladem je funkční Docker s Compose. První Agent získá obraz Orchestrátoru z OCI registru nebo ověřené offline sady. Veřejný klíč vydavatele musí být k dispozici před stažením prvního obrazu.

### Jednorázové založení prostředí

1. **Instalace Agenta.** Správce ověří podepsanou sadu a v jejím adresáři spustí `docker compose up -d`. Agent vytvoří trvalou identitu uzlu a deník. Místní správce výslovně zahájí párování.
2. **Párování.** 4OpenAdmin přes privátní síť nebo tunel ověří otisk certifikátu získaný z konzole stroje. Jednorázový kód má omezenou platnost a počet pokusů. Přímé API dovolí jen inventář a založení správy.
3. **Plán.** Správce vybere název prostředí, adresu HTTPS, zdroj obrazů a variantu databáze správy. Agent zkontroluje platformu, prostor, porty, oprávnění a závislosti. Chybějící předpoklad zobrazí před potvrzením.
4. **Instalace.** Po potvrzení Agent ověří podpis a digest obrazu, připraví provozní účet, TLS, oddělené podpisové a šifrovací klíče a trvalé úložiště Data Protection. Přes Controller spustí inicializaci vyhrazené databáze a kontejner Orchestrátoru.
5. **Převzetí správy.** Orchestrátor ověří původního Agenta podle identity z instalačního plánu. 4OpenAdmin získá profil a jednorázovou výzvu vázanou na spárovaného klienta. Správce založí účet a aktivuje MFA přímo u Orchestrátoru.
6. **Dokončení.** Po ověření prvního přihlášení a spojení Agenta Orchestrátor převezme řízení. Agent zneplatní párovací údaje, uzavře dočasné API a uloží dokončení do deníku. V konzoli je jeden uzel a žádná herní instance.

### Přerušení instalace a další servery

Po restartu Agent načte stav původního plánu a porovná jej se skutečnou instalací. Existující klíče, databázi ani účet nepřepíše. Ztracený přístup vyžaduje místní obnovu. Nedostupnost Orchestrátoru nikdy sama neotevře párování.

Další uzel dostane jednorázovou pozvánku pro konkrétní prostředí. Agent vygeneruje vlastní pár klíčů, ověří Orchestrátor a požádá o registraci. Po schválení obdrží certifikát a inventarizuje stroj. Druhý Orchestrátor se neinstaluje.

### Jaké údaje uchovat pro obnovu

Uložit zálohu databáze správy, odděleně chráněné klíče a certifikáty, identitu uzlu a deník Agenta. Před nasazením do produkce ověřit obnovu v izolované síti včetně přihlášení správce, platnosti MFA a dohledání dříve přijaté operace.

## 6. Manifest infrastruktury v YAML

Správce popíše požadovaný stav v YAML nebo upraví stejné hodnoty v 4OpenAdminu. Obě cesty používají jedinou validaci a schvalování. Navržený formát 4Open má vlastní schéma. Příkaz Docker Compose jej neumí aplikovat.

### Příklad instance Europe po přidání Mapy 02

```yaml
apiVersion: 4open.io/v1
kind: GameInstance
metadata:
  name: europe
  environment: production
  baseRevision: 12
spec:
  packageSet: "europe-pilot-1"
  database:
    connectionRef: game-database
  reconciliation:
    mode: Assisted
    stoppedService: RequireApproval
    missingContainer: RequireApproval
    configurationDrift: Notify
  services:
    - {name: login-01, type: Login, node: node-a, state: Running}
    - {name: patch-01, type: Patch, node: node-a, state: Running}
    - {name: log-01, type: Log, node: node-a, state: Running}
  groups:
    - id: 1
      world: {name: world-01, node: node-a, serverId: 1, state: Running}
      maps:
        - name: map-01
          node: node-a
          serverId: 1
          state: Running
          configuration: {channels: [1, 2]}
        - name: map-02
          node: node-b
          serverId: 2
          state: Running
          configuration: {channels: [3, 4]}
          resources: {cpu: 2, memory: 4GiB}
```

Hodnoty jsou ukázkové. Revize 12 obsahuje první čtyři služby. Uzly, sada schválených balíčků, směrování kanálů a odkaz na databázi musí v cílovém prostředí existovat. Příklad neobsahuje přihlašovací údaje. Při prvním založení je výchozí revize 0.

**Rozdělení definic.** Infrastructure popisuje uzly a sítě, GameInstance rozmístění a konfiguraci. Podepsaný Package určuje obraz, schéma, porty, svazky a závislosti. Pole packageSet vybírá sadu z katalogu.

## 7. Od návrhu změny ke schválené revizi

Orchestrátor uchovává schválený požadovaný stav ve verzované databázi. YAML slouží k přenosu a kontrole změn včetně porovnání v Gitu. Úprava souboru na disku sama žádný kontejner nezmění.

```mermaid
flowchart LR
    Y[YAML nebo Admin] --> V[Validace]
    V --> D[Porovnání]
    I[Inventář Agentů] --> D
    D --> P[Plán a potvrzení]
    P --> R[Nová revize]
    R --> A[Kroky Agentů]
    A --> I
```

### Příklad přechodu z revize 12 na 13

1. **Validace.** Orchestrátor odmítne neznámou verzi schématu, duplicitní klíče, nepovolená pole a konflikty identit. Ověří oprávnění, vazbu na World, verze protokolů a databáze. Ze sady balíčků určí konkrétní otisky obrazů.
2. **Porovnání.** Proti revizi 12 a čerstvému inventáři přibude jedna Mapa na uzlu B. Zbývající čtyři služby beze změny. Agent B ověří místo, porty, prostředky a síť. Dopad na World se ověří před schválením.
3. **Potvrzení.** Správce vidí cíle, změny, zásahy do provozu a možnosti návratu. Potvrzení je vázáno na otisk plánu, jeho platnost, výchozí revizi a přiřazení. Při souběžné úpravě se náhled zneplatní.
4. **Zápis a provedení.** Orchestrátor v jedné transakci uloží revizi 13, rezervaci, audit a kroky čekající na vydání. Každý Agent dostane pouze kroky pro svůj uzel. Když se požadovaný stav už shoduje se skutečností, nevznikne další zásah.

### Když nasazení nedoběhne

Revize 13 zůstane požadovaným stavem. Admin zvlášť zobrazí poslední ověřený stav jednotlivých služeb a nedokončené kroky. Po kontrole lze dokončit chybějící kroky. Návrat k definici z revize 12 vytvoří nový plán nad aktuálním stavem a po potvrzení další revizi.

> Chybějící služba v importu se zobrazí jako návrh na odebrání. Vyžaduje výslovné potvrzení dopadu. Smazání datových svazků vyžaduje samostatnou operaci. Opakování téhož importu se starou výchozí revizí se odmítne.

## 8. Agent a Docker Engine API

Agent přijme typovaný krok s cílem, očekávaným stavem, revizí přiřazení, otiskem obrazu a dobou platnosti. Nezávisle zkontroluje lokální pravidla a skutečnou identitu kontejneru. Orchestrátor nemá přístup k Docker socketu. Na uzlu pracují dvě oddělené pomocné komponenty.

| Komponenta | Povolená činnost |
|---|---|
| Docker Observer | Inventář, detaily kontejnerů, události, stav a metriky. Vrací jen potřebná pole bez hesel, proměnných prostředí a soukromých klíčů. |
| Docker Controller | Ověření cíle, stažení povoleného obrazu, vytvoření sítí a svazků podle profilu, vytvoření, spuštění, zastavení a řízená výměna kontejneru. |

### Příprava a aktivace na uzlu B

1. **Identifikace.** Observer zavolá `GET /containers/json?all=1` a podrobnosti načte přes `GET /containers/{id}/json`. Štítky s předponou `io.4open.` nesou ID služby, instance, Agenta a revizi nasazení. Agent porovná údaj s evidencí, ID kontejneru a identitou spuštění.
2. **Příprava.** Controller ověří důvěryhodný podpis a stáhne obraz podle digestu přes `POST /images/create`. Zkontroluje dostupný obraz, sítě a svazky. Agent připraví validovanou konfiguraci bez tajných hodnot v deníku.
3. **Aktivace.** Po schválení kroku vytvoří kontejner přes `POST /containers/create`. Uloží vrácené ID a spustí jej přes `POST /containers/{id}/start`. Při ztrátě odpovědi nejprve ověří výsledek v deníku a inventáři.
4. **Pozorování.** Observer sleduje `GET /events`. Po přerušení odběru událostí a pravidelně za běhu obnoví úplný inventář včetně zastavených kontejnerů. Agent odešle změny i stáří měření. Verzi API dohodne s místním Docker Engine.

### Co se změní v repozitáři

Dnešní [lokální Compose](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/docker-compose.admin.yml#L49-L106) připojuje řídicí socket pomocné služby k Orchestrátoru. Při migraci tuto vazbu odstraníme a rozšíříme [řídicí službu Agenta](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/4OpenAgent/compose.control.yaml) o operace nasazení. Přechod ověříme i s odpojeným Agentem.

### Bezpečnostní hranice

Přístup k Docker socketu je vysoce privilegovaný. Připojení souboru socketu jen pro čtení samo nezakazuje změny přes API. Pomocné služby vystaví úzkou lokální sadu operací bez obecného proxy a shellu. Odmítnou cizí kontejner, neschválený obraz, privilegovaný režim, hostitelské jmenné prostory a libovolné připojení cest hostitele. Hra i Agent zůstanou bez přímého socketu.

## 9. Nasazení, konfigurace a aktualizace

První šablona vytvoří Login, Patch, Log, jeden World a jednu Mapu. Další Mapy lze přidat na jiné uzly. V první etapě správce vybere připravené herní databáze a ověřenou sadu herních dat. Instalátor nesmí měnit herní pravidla ani míchat nekompatibilní verze dat a klienta.

### Ověření nasazení Mapy 02

Po spuštění Mapy ověří Agent B novou identitu procesu. U starší verze načte stav přes CT, u nové přijme registraci a ověří připravenost. Agent A dodá čerstvý seznam Map z Worldu. Pro úspěch musí souhlasit skupina, číslo Mapy, generace registrace a kanály 3 a 4. Jestliže služby tyto důkazy neposkytují, Admin ukáže omezený rozsah ověření.

### Jak řešit odchylku od požadovaného stavu

| Režim | Rozsah reakce |
|---|---|
| Observe | Ukázat rozdíl mezi požadovanou revizí a hlášením Agenta. Nevydávat automatické zásahy. |
| Assisted | Doporučený výchozí režim. Uplatnit výslovně povolenou obnovu. U chybějícího kontejneru nebo jiné verze nabídnout plán ke kontrole. |
| Automatic | Provádět jen schválené druhy nápravy při čerstvém měření a platném přiřazení. Konflikt identity vždy zastaví zásah. |

V ukázce vyžaduje zastavená služba souhlas. Příkaz Stop přes Admin uloží požadavek Stopped a vypne obnovu. Zastavení ručně v Dockeru pouze změní zjištěný stav. Cizí kontejnery zůstanou v inventáři bez zásahu.

### Konfigurace a tajné údaje

Hodnoty se skládají v pořadí výchozí nastavení, prostředí, instance, skupina, typ služby a konkrétní služba. Schéma určí povolené přepisy a způsob použití změny za běhu, po znovunačtení, restartu nebo novém nasazení. Správce předem uvidí rozdíl výsledných hodnot a původ každé změny.

Do plánu a auditu patří pouze odkazy na tajné údaje. Agent dostane přístup jen k hodnotám potřebným pro přidělenou službu. Soukromé klíče mají zůstat na cílovém stroji.

### Aktualizace a návrat

Před odstávkou připravit a ověřit obrazy na všech cílech. Při nekompatibilní změně uzavřít přihlašování, dokončit ukládání postav, zastavit Mapy před Worldem a spustit je v opačném pořadí. Před otevřením přihlášení ověřit registrace a funkční průchod klientem. Návrat verze povolit jen při kompatibilitě konfigurace a dat.

Při selhání nasadit obraz s původním digestem a revizi konfigurace, pokud to formát dat dovoluje. Po nevratné migraci zastavit automatický návrat, ponechat údržbu a vyžádat rozhodnutí o obnově ze zálohy.

## 10. Spolehlivost a obnova po výpadku

**Přijetí příkazu, jeho provedení a připravenost služby mají samostatný výsledek.** Admin zobrazí všechny tři. Orchestrátor dokončí ověřování i po odpojení správce. Změna filtru výpisu v konzoli nemění cíl probíhajícího zásahu.

### Záznam operace

Každá operace má stabilní `OperationId`, každý vykonávaný krok vlastní `StepId`. Příkaz nese cíl, revizi přiřazení, očekávanou identitu procesu, čas platnosti a otisk obsahu. Identitu odesílatele ověřuje relace. Správce musí mít oprávnění při potvrzení i před vydáním pokynu.

Orchestrátor uloží plán a rezervaci před odesláním. Agent uloží záměr před změnou systému a následně výsledek. Shodný krok vrátí uložený stav, rozdílný obsah se stejným ID je konflikt. Pro vícekrokové plány je třeba změnit dnešní unikátnost `OperationId` v tabulce `ProcessSteps` a zachovat ochranu starých záznamů.

| Událost | Reakce systému |
|---|---|
| Odpověď na restart se ztratila | Orchestrátor načte původní výsledek. Pokud jej nelze doložit, zachová rezervaci a vyžádá kontrolu. Restart znovu neodešle. |
| Agent je offline | Měření postupně ztratí platnost. Nové zásahy jsou blokované i na lokálním stroji. Nedostupnost Agenta není důkaz zastavení služby. |
| Výpadek Orchestrátoru | Hra běží dál. Agent ukládá stav již přijatých kroků. Po obnově ověří přiřazení a odešle snímek i výsledky. |
| Neshoda konfigurace | Orchestrátor ukáže rozdíl požadovaného a zjištěného stavu. Opravu verze nebo konfigurace předloží ke schválení. |
| Selhání aktualizace správy | Místní Agent dokončí předem schválený plán podle deníku. Při nevratné změně dat zastaví postup a vyžádá obnovu. |

### Co smí běžet autonomně

Automatickou obnovu plánuje Orchestrátor jen pro ověřeně zastavenou službu s povoleným pravidlem, dostupnými závislostmi a limitem pokusů. Údržba ji pozastaví. Ruční zastavení ji pro danou službu vypne. Pro každý proces se zvolí jediný správce restartů, aby si pravidla Dockeru, systému a Orchestrátoru nekonkurovala.

Docker po spuštění obnoví sadu Agenta podle její restartovací politiky. Agent umí obnovit poslední schválenou instalaci Orchestrátoru podle lokálního plánu. Nouzové obnovení zálohy nebo změna důvěry vyžaduje místní ověření správce.

## 11. Od CT ke společnému frameworku

Nejprve se změní vlastník administrativního spojení. Následně lze měnit formát zpráv po jednotlivých službách. Hranici migrace určuje účel konkrétní zprávy. Některé zprávy označené CT používá i původní klient nebo komunikace Mapy s Worldem.

### Přepnutí bez dvojího vykonání

1. **Inventura.** Pro každou operaci sepsat odesílatele, příjemce, účinek, způsob ověření, hlášení po připojení a pravidla bezpečného opakování. Zahrnout původní CT nástroje, plánované události a lokální AutoStart.
2. **Převod spojení.** Dokončit nebo vyřešit rozpracované zásahy. Zastavit přímý konektor Orchestrátoru a povolit identitu lokálního Agenta. World i Map dnes omezují řídicí relaci. Dvě aktivní CT spojení nelze předpokládat.
3. **Srovnání čtení.** Agent porovná CT s novým hlášením téže služby v testovacím prostředí. U zápisů existuje pro každý cíl a funkci jediná povolená trasa. Nejasný výsledek nikdy nevyvolá pokus druhou cestou.
4. **Vyřazení.** Po doložení shody odstranit příslušný administrativní handler, oprávnění a nepotřebný port. Návrat během migrace vede přes CT adaptér Agenta po uzavření novější trasy.

| Služba | Co převést a co ověřit |
|---|---|
| TLogSvr | Začít počítadly přijatých a odmítnutých zpráv. Při výpadku správy musí dál fungovat příjem herních logů přes UDP. |
| TPatchSvr | Oddělit monitoring od distribuce záplat a přenést úklid neaktivních relací na časovač. Zachovat klientské zprávy CT pro patchování. |
| TLoginSvr | Porovnat počty spojení, dostupnost a průběh přihlášení. Prověřit starou výjimku pro řídicí IP před jejím odstraněním. |
| TWorldSvr | Přenést přehled Map, kanálů, hráčů, generací registrací a obnovu aktivních událostí. Poté dotazy, GM příkazy a citlivé změny stavu. |
| TMapSvr | Převést metriky, oznámení a GM zásahy do stávající herní fronty. Zachovat přesuny postav mezi Worldem a Mapou. |

**Oznámení hráčům** ukazuje rozdíl mezi protokoly. Zápis do CT spojení dokládá odeslání. Nový handler může potvrdit zpracování službou. Ani jedno samo o sobě nedokládá zobrazení zprávy všem hráčům.

## 12. Pořadí realizace a přejímka

První dodávka má prokázat fungování správy bez předem vytvořené herní instance. Další kroky používají stejný model registrace a vykonávání. Pořadí vyjadřuje technické závislosti, termíny a odhady pracnosti určí implementační plán.

| Milník | Podmínka dokončení |
|---|---|
| 1 · Prázdný uzel | Agent bez Patch se připojí k testovacímu Orchestrátoru. Admin zobrazí uzel bez herní instance. Neznámá služba čeká na převzetí. |
| 2 · Jediný vykonavatel | Stejný restart funguje na lokálním i vzdáleném uzlu. Orchestrátor nemá přístup k Dockeru ani k řídicím portům hry. Ztracená odpověď nezpůsobí druhý restart. |
| 3 · První instalace | Na Linuxu i ve Windows s Dockerem založit správu z jediné sady Agenta. Ověřit přerušení po vytvoření databáze, opakovaný start, MFA a uzavření párování. |
| 4 · Nasazení hry | Import přes YAML přidá jen Mapu 02. Ověřit kanály, export, prázdný rozdíl po opakování, odmítnutí staré revize, výpadek událostí a návrat verze bez ztráty dat. |
| 5 · Náhrada CT | Pro každou funkci doložit shodu a audit. Ověřit přihlášení, patchování, změnu Mapy, událost a doručení oznámení bez duplicity. |
| 6 · Celá platforma | Doplnit nasazení databázových kontejnerů, obnovu ze zálohy, aktualizaci Agenta a Orchestrátoru a správu 4Open-Web. |
| 7 · Přímý herní provoz | Nahradit MW až po ověření kompatibility, obnovy relací, integrity herních dat a srovnání výkonu se současným řešením. |

### Příprava na budoucí náhradu MW

Již v první etapě oddělit transport, serializaci a zpracování zpráv. Zachovat pořadí souvisejících zpráv a jedinou frontu změn herního stavu. Při novém spojení zneplatnit staré odpovědi. Pravidla obnovy postavy určuje World a Map podle aktuálního stavu přechodu.

Pro migraci zaznamenat referenční průchody přihlášením, změnou hlavní Mapy a odpojením během teleportace. Porovnat uložení a nové načtení postavy, latenci p95 a p99, propustnost, alokace a velikosti front. Meze přijatelnosti stanovit před přepnutím na základě měření MW.

> U každého milníku evidovat zvlášť test v paměti, běh se skutečným Agentem a hostitelem, databázové ověření a případný průchod původním klientem. Dokument výsledky těchto testů nepředjímá.

## 13. Rozhodnutí před implementací

Serverové komponenty poběží v Dockeru. Správce bude požadovaný stav popisovat v YAML a Agent bude změny provádět přes Docker API. Následující návrhy ještě čekají na rozhodnutí.

| Otevřená volba | Doporučení a důsledek |
|---|---|
| Společné vydání | Doporučujeme samostatné obrazy komponent a podepsaný manifest Release, který sváže kompatibilní digesty, schéma databáze a verze protokolů. Alternativou je sada zadaná přímo v katalogu. |
| Databáze správy | Pro samostatný první server prověřit vestavěnou SQLite v produkci. Alternativou je automaticky připravený SQL Server. Připojení k externímu SQL Serveru je mezikrok pro pilotní nasazení. |
| Zdroj obrazů | Pro pilot připravit podepsanou offline sadu. Pro online distribuci zvolit správce podpisového klíče, postup rotace a pravidla pro odvolání vadné verze. |
| Prvotní párování | Navrhujeme dočasné API omezené na privátní rozhraní s ověřením otisku. Pro prostředí bez příchozího spojení podporovat místního průvodce nebo tunel. |

**Předpoklady pro první server.** Dokud není ověřená produkční vestavěná databáze nebo automatická příprava kontejneru SQL Serveru, lze ověřit pilot s dostupným SQL Serverem. Pilot vyžaduje dostupnou databázi mimo nový uzel. Herní databáze mají vlastní životní cyklus.

### Podklady v repozitáři

Návrh vychází z [revize 0e37504](https://github.com/t-vanek/4Open/commit/0e375041173b43e648f84506960a9ef31ada6f28) větve `feature/4openadmin-monitoring`. V této revizi má desktop verzi 0.6.6, Orchestrátor 0.6.3 a Agent 0.6.1. Odkazy vedou na kontrolovanou revizi. Stav produkčního nasazení nebyl ověřován.

- [ControlHost.cs](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/ControlHost.cs#L120-L189) a [ControlHub.cs](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/ControlHub.cs#L205-L236) ukazují inicializaci, podmínky databáze a dvě větve vykonávání zásahů.
- [InstanceRegistry.cs](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Agents/InstanceRegistry.cs#L21-L39) vyžaduje lokální Patch a World pro každou přítomnou skupinu. [AgentSessions.cs](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Agents/AgentSessions.cs#L34-L72) omezuje současné CT trasy.
- [AgentControls.cs](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Agents/AgentControls.cs#L290-L361), [ProcessJournal.cs](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/4OpenAgent/FourOpen.Agent.Worker/ProcessJournal.cs#L25-L78) a [ServiceVerification.cs](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/4OpenOrchestrator/FourOpen.Orchestrator.Contracts/ServiceVerification.cs#L85-L138) popisují uložení pokynu, zjištění výsledku a kontrolu provozu.
- [PatchService.cs](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/TPatchSvr.Net/TPatch.Server/PatchService.cs#L168-L190), [WorldService.Authorization.cs](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/TWorldSvr.Net/TWorld.Server/World/WorldService.Authorization.cs#L8-L30) a [MapService.Gm.cs](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/TMapSvr.Net/TMap.Server/Map/MapService.Gm.cs#L331-L375) dokládají zvláštní případy CT a omezení relací.
- [WorldLink.cs](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/TMapSvr.Net/TMap.Server/Net/WorldLink.cs#L37-L108) a [WorldService.cs](https://github.com/t-vanek/4Open/blob/0e375041173b43e648f84506960a9ef31ada6f28/Servers/TWorldSvr.Net/TWorld.Server/World/WorldService.cs#L438-L465) ukazují obnovu spojení a předání hlavní Mapy.
