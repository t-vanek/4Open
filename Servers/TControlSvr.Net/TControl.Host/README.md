# TControl.Host 2.0.0-preview.10

## Ochrana operátorů v preview.10

[Postup nastavení účtu](../../../Tools/4OpenAdmin/docs/README.md#přístup-operátorů-od-0120) popisuje přihlášení i obnovu. Před nasazením zálohujte databázi, certifikáty a svazek klíčů Data Protection. Hostitel v profilu `4open` používá původní adresář `/var/lib/4open/keys`. Instalace doplňuje dvě tabulky prostřednictvím `--init-db`. Starší hostitel neposkytuje příznak `SupportsSecurity`.

| Nastavení | Účel |
|---|---|
| `OperatorMail__Host`, `OperatorMail__Port` | SMTP pro účty operátorů. Výchozí port je 587. |
| `OperatorMail__ImplicitTls` | Hodnota `true` zapíná TLS přímo při připojení. Výchozí režim vyžaduje STARTTLS. |
| `OperatorMail__From`, `OperatorMail__Alert` | Odesílatel a schránka pro oznámení správci. |
| `OperatorMail__User`, `OperatorMail__Password` | Volitelné přihlašovací údaje k SMTP. Heslo dodávejte ze správy tajemství. |
| `OperatorMail__DevCertificate` | Přesný certifikát místního Mailpitu. Nastavení se uplatní pouze ve vývojovém prostředí. |

Místní profil zachycuje zprávy v Mailpitu. Přístup k jeho webu umožňuje číst resetovací kódy. Pro skutečný provoz nakonfigurujte zabezpečený SMTP server, schránku správce a ověřené adresy jednotlivých operátorů. Pošta čeká v omezené frontě v paměti. Při výpadku SMTP nebo restartu před doručením si vyžádejte nový kód nejdříve za minutu.

Přihlášení má limit 60 požadavků z adresy za minutu. Samostatný limit obnovy je 12. Výchozí pravidla účtu sledují 15 minut. Po třetí chybě následuje jednorázová místní CAPTCHA, od páté chyby minuta čekání, od osmé pět minut a od desáté patnáct minut s oznámením. Další série mohou dobu prodloužit až na hodinu. Čas určuje server. Po úspěchu se počítadlo smaže. Změny pravidel provádí správce pod vlastním účtem v modulu Bezpečnost.

Zásahy do jiných účtů vyžadují roli 1 s právem číst audit, důvod a opětovné ověření. Vlastní přístup nelze pozastavit. Správní blokaci může odstranit pouze pověřený správce. Změna hesla, druhého faktoru, odvolání relace a změna aktivace mění bezpečnostní razítko účtu. Původní přístupové i obnovovací tokeny tím ztratí platnost. Rezervace pro návrat se stejným razítkem zůstává omezena na 30 sekund.

[Vývoj 4OpenAdmin](../../../Tools/4OpenAdmin/docs/README.md) · [Architektura v2](../../../Tools/4OpenAdmin/docs/ARCHITECTURE.md) · [Připojení desktopu](../../../Tools/4OpenAdmin/DISCOVERY.md)

TControl.Host je alternativní spustitelný server pro .NET 10. Jedna osobní relace přes SignalR na `/admin/v2` slouží ke čtení, povoleným změnám a příjmu událostí. Host používá stávající herní konektory, plánovač i správce procesů. V tomto režimu se neotevírá starý port 3615. Spouštějte jediného správce pro dané prostředí. Každé prostředí potřebuje vlastní databázi správy a vlastní soukromý adresář stavu procesů.

## Závislosti služeb v preview.9

Z preview.8 stačí nasadit nový host a desktop. Databáze, profily i oprávnění zůstávají stejné. Při přechodu ze staršího vydání nejprve projděte příslušné migrační kroky níže. Starší desktop může nová data ignorovat. Nový desktop s preview.8 nadále zobrazí monitoring, vyhodnocení podmínek bude nedostupné.

**Pravidla slouží pouze k simulaci.** Ani stav „Blokováno“ nebo „Údržba“ nezastaví dnešní AutoStart, ruční spuštění ani restart. Zásahy stále vyžadují oprávnění, aktuální náhled a potvrzení. Pro skutečnou odstávku ověřte restart každého člena skupiny.

### Konfigurace

1. V detailu služby ověřte čísla ID. V příkladu má World ve skupině 1 ID 66305, Map 01 má ID 66561. Zkontrolujte skutečnou topologii svého prostředí.
2. Do konfigurace hostitele v `appsettings.json` vložte sekci z [příkladu pravidel](service-policies.example.json) se svými ID. Soubor příkladu se automaticky nenačítá. Alternativně nastavte `ServicePolicies__Rules__0__ServiceId`, `ServicePolicies__Rules__0__TargetId` a `ServicePolicies__Rules__0__Kind`.
3. Po restartu hostitele otevřete **Služby → Topologie → Závislosti**. Zkontrolujte také chybějící ID. Po odstranění sekce a restartu hostitele zůstanou jen vestavěné kontroly a vliv restartu spravovaného Worldu ve skupině.

Každé pravidlo popisuje službu `ServiceId` ve vztahu k cíli `TargetId`. ID musí být nenulové. Identické vazby se sloučí. Konfigurace přijme nejvýše 1 024 pravidel a 1 024 ID v poli `Maintenance` pro simulaci údržby. Neplatný druh nebo překročení limitu odmítne host při startu. Chybějící službu a cyklus lze naopak diagnostikovat za provozu.

| Kind | Význam při simulaci |
| --- | --- |
| `Requires` | Spravovaný cílový proces musí běžet. U vzdálené služby se ověřuje odezva. |
| `RequiresHealthy` | Navíc vyžaduje odpověď z aktuálního spojení starou nejvýše 60 sekund. |
| `After`, `Before` | Pořadí při spuštění. `Before` se zobrazuje jako obrácené `After`. |
| `Wants` | Volitelná vazba může upozornit na omezený provoz. Sama nebrání návrhu spuštění. |
| `ConflictsWith` | Vzájemný konflikt. Bez potvrzení zastavení cíle nelze potvrdit splnění podmínky. |
| `RequiresRegistration` | V2 zatím nepřenáší potvrzení registrace Map ve Worldu. Výsledek u existujícího cíle zůstane neověřený. |
| `StopWith` | Informativní vztah pro společnou odstávku. Nerozšiřuje plán zastavení. |

`WorldRestart` je vyhrazená vazba. Host ji vytváří ze stavu restartu spravovaných Worldů ve stejné skupině. Samotné zařazení do skupiny nedokládá herní spojení. Pro běžící služby systém rozlišuje problémy procesu, odezvy a závislostí. Pro návrh spuštění vyžaduje zastavený spravovaný proces, odpojené spojení, povolený AutoStart a restart, splněné povinné podmínky a uplynulou prodlevu. Při rozpracovaném zásahu doporučí vyčkat.

### Přenos a konzistence

Host pořídí stav procesů a snímek v jedné operaci přes `ControlMailbox`. Podmínky následně vyhodnotí mimo frontu v pořadí od předpokladů k závislým službám. Výsledek `Telemetry.Observation` posílá stávající relací SignalR. Při stáří monitorovacího cyklu od pěti sekund výsledek označí za neověřený. Klient kontroluje epochu serveru a pořadové číslo topologie. Při ztrátě živých dat v detailu skryje doporučení.

## Přechod na preview.8

1. Zastavte zadávání změn a nechte doběhnout `Dispatches`. Zastavte starý host, zazálohujte samostatnou databázi správy, adresář stavu procesů a klíče.
2. S původním připojením a konfigurací spusťte `dotnet TControl.Host.dll --init-db` pod migračním účtem. Instalace vytvoří `ServiceHistoryIndex`, doplní indexy auditu a po dávkách po 100 plánech ověří a doplní vazby ze `ServiceActionReports`. Běžný účet hostitele potřebuje SELECT a INSERT na `ServiceHistoryIndex` a SELECT, INSERT a UPDATE na `ServiceActionReports`. Herní databáze se nemění.
3. Spusťte jedinou instanci hostitele. Ověřte monitoring a práva operátorů. Poté aktualizujte konzoli a desktop. Staré zápisy V2 vrátí `PreviewRequired`. Nový desktop na preview.6 monitoruje služby bez jejich ovládání. Původní protokol TCP v1 zůstává samostatný.

Při chybě migrace nespouštějte novou verzi. Ověřte nahlášené ID účtu a operace proti záloze, opravte příčinu a spusťte `--init-db` znovu. Potvrzené dávky zůstávají zachované. Při návratu na preview.7 nejprve vyprázdněte frontu a zastavte hostitele. Přidané tabulky a indexy ponechte. Před dalším spuštěním preview.8 zopakujte migraci i kvůli novým zásahům z preview.7.

### Vlastní historie a audit

Kromě `services.read` vyžaduje `ListMyServiceActions` právo `operations.read.own`. Vlastníka určí přihlášená relace. Bez ID služby se vrací jeden hlavní cíl na plán. Filtr služby zahrne i účast v plánu zastavení celého Worldu. ID 0 označuje změnu AutoStartu. Rozsah plánu sám nepotvrzuje provedení. Stav a důvod pocházejí z `Receipts`, provedené kroky z `GetServiceActionReport`. Starší záznamy bez plánu lze dohledat přes `GetOperation`.

`SearchAudit` vyžaduje `audit.read`. Při hledání operace zadejte také ID operátora. Volání `ExecuteServiceAction` se zaznamená s ID operace i při odmítnutí. Výsledek `Handled` potvrzuje zpracování volání. Změnu služby ověřte samostatně podle výsledku operace. Starší auditní události bez vazby se zpětně nepřiřazují. Právo k auditu neposkytuje přístup k plánům jiných účtů.

Oba dotazy používají UTC od začátku včetně do konce bez uvedeného okamžiku. Maximální interval je 31 dní. Stránka obsahuje standardně 50, nejvýše 100 záznamů. Kurzor platí 15 minut pro daný běh serveru, účet, typ dotazu, časové okno, filtry a limit. Při změně filtrů nebo po chybě `InvalidCursor` začněte od první stránky. Při změně stavu během listování může řádek přestat odpovídat filtru.

### Potvrzení zásahu

Zápis vyžaduje `services.read`, `operations.read.own` a právo konkrétní akce. Pro samostatnou změnu restartu přibylo `services.restart-policy.write` u rolí 1 až 4. Výchozí práva lze omezit přes `Permissions`. Pro zápisy služeb použijte nezávislé seznamy `ServiceGroups__Roles__4=1,2` a `ServiceGroups__Operators__<GUID>=2`. Použije se průnik. Omezený účet nemůže měnit globální AutoStart. Identifikátor plánu je jednorázový a platí jen na původním spojení.

V konzoli vyžádejte náhled přes `start ID`, `stop ID`, `reconnect ID`, `restart-policy ID on|off` nebo `autostart on|off`. Zkontrolujte cíle a do 30 sekund potvrďte pomocí `confirm PLAN_GUID`. Pro sledování použijte `operation GUID` a `report GUID` s ID operace. Čtení se omezuje na vlastní operace. Audit vyžaduje zvláštní právo.

Zastavení Worldu potlačí restarty spravovaných služeb ve skupině. Po spuštění Worldu obnovte restarty ostatních samostatně. Při výsledku `Partial` ověřte v podrobnostech neuložené hodnoty a zopakujte jen příslušný zápis `restart-policy`. U procesu se po spuštění povolí restart. Po opětovném připojení ověřte první odpověď z nového spojení. Globální AutoStart může v příštím cyklu spustit zastavené služby s povoleným restartem.

## Změny mezi preview.5 a preview.6

V tomto kroku se profily, osobní účty, MFA a schéma SQL nezměnily. Protokol v2 nově posílá volitelný režim správy procesu, generaci a začátek spojení služby, generaci měření a čas snímku i cyklu TControlu. Po navázání spojení čeká klient na první odpověď z nového spojení. Odpojení předchozího spojení ani jeho opožděná odpověď nemohou změnit aktuální stav. Dlouhodobá maxima se při obnově spojení zachovají.

V Avalonii od 0.1.4 rozlišujte sloupce Proces, Spojení a Monitoring. „Neověřeno“ u procesu znamená, že jeho stav nelze přímo zjistit. „Bez odezvy“ znamená více než 60 sekund bez odpovědi při otevřeném spojení. Zastavený proces se zobrazí ke kontrole, protože plánovanou odstávku zatím nelze odvodit. Při ztrátě spojení s TControlem nebo opoždění dat o 5 sekund se řádky ztlumí. Zápisy z desktopu se obnoví až po ověření aktuálnosti. U připojení ke staršímu hostiteli preview.5 počítejte s omezeným ověřením původu měření.

## Přechod z preview.4

Nejdříve aktualizujte TControl.Host a potom desktop. Profily, databázové schéma, klíče a registrace MFA se nemění. Server nadále obsluhuje dosavadní konzoli i desktop 0.1.2. Verze 0.1.3 vyžaduje nativní protokol 2. Při odpovědi staršího serveru se odeslání hesla zastaví.

Pro účet s druhým faktorem vrací autorizační endpoint po správném heslu jednorázovou výzvu s platností 90 sekund. Výzva patří ke konkrétnímu účtu, jeho bezpečnostnímu razítku, roli a autorizačním parametrům včetně PKCE, state a ochrany CSRF. Server před přijetím kódu znovu ověří aktivaci účtu. V paměti udržuje nejvýše 512 současných výzev. Po restartu je nutné zadat heslo znovu. Audit rozlišuje MfaRequired, Denied a Verified. Klient získá autorizační kód až po dokončení všech požadovaných kroků.

## Přechod z preview.3

Aktualizujte hostitele před nasazením nového desktopu. Databázové schéma se nemění. TControl.Host nově poskytuje nativní výzvu na autorizačním endpointu pro 4OpenAdmin. Dřívější postup v konzoli nadále funguje. V prostředí s nastaveným `Identity__Issuer` použijte `dotnet TControl.Host.dll --export-profile "4Open • Produkce" > 4openadmin.profiles.json`. Soubor přeneste vedle knihovny desktopu a zabezpečte ho proti změnám. Podrobnosti jsou v `Tools/4OpenAdmin/DISCOVERY.md` a v balíčku v `desktop/DISCOVERY.md`.

## Přechod z preview.2

Zastavte předchozího hostitele, zazálohujte samostatnou databázi správy i klíče a se stejnou konfigurací spusťte `dotnet TControl.Host.dll --init-db`. Příkaz doplní tabulku GameReports. Lze jej spustit opakovaně. Běžný účet služby potřebuje práva SELECT, INSERT a UPDATE nad GameReports. Před nasazením ověřte obnovu ze zálohy. Do herní databáze se tato tabulka neinstaluje.

## Herní příkazy v preview.3

Modul TControl.GameCommands používá lokální handlery Wolverine. Čekání na World probíhá mimo frontu ControlWorker. Na stejné relaci lze souběžně volat až čtyři metody. Do konzole přibyly následující příkazy.

| Konzole | Metoda klienta | Význam |
|---|---|---|
| `items 1 77` | FindItemsAsync | Vyhledá předmět číslo 77 ve skupině 1 |
| `items 1 0 Café` | FindItemsAsync | Hledá podle názvu, nejvýše 128 znaků Latin-1 |
| `announce 1 Restart za 15 minut.` | PreviewAnnouncementAsync | Vrátí náhled pro jednu skupinu |
| `announce all Restart za 15 minut.` | PreviewAnnouncementAsync | Výslovný výběr všech povolených skupin |
| `send PREVIEW_GUID` | SendAnnouncementAsync | Vypíše OperationId a potvrdí konkrétní náhled |
| `game-operation GUID` | GetGameOperationAsync | Načte vlastní výsledek podle OperationId |

World je identifikován službou i konkrétním TCP spojením. Protokol vrací 32bitové číslo dotazu. Limit čekání je 3 s, nejvýše 32 služeb World v dotazu, 128 rozpracovaných požadavků na World a 2 048 položek v jedné odpovědi. Výsledek každého World má vlastní stav. `EmptyUnverified` znamená, že World vrátil nulu záznamů, což se může stát také při chybě herní databáze. Rozlišují se i stavy Timeout, Malformed, TooManyItems, Disconnected a Unavailable.

Náhled platí 60 sekund a je v paměti konkrétního hostitele. Platí limit 16 aktivních náhledů na osobu a 256 celkem. Text musí mít 1 až 1 024 bajtů v Latin-1 bez řídicích znaků. České znaky mimo tuto sadu vyžadují dohodnutou změnu herního protokolu. Ve skupině mají přednost připojené služby Relay. Pokud žádná není připojená, použijí se připojené Map dané skupiny. Nedostupné skupiny zůstávají v přehledu. Změna příjemců nebo výměna spojení před potvrzením vrací Rejected s důvodem TargetChanged. Připravte nový náhled.

Před zápisem se společně uloží úmysl, identifikátor náhledu a seznam cílů. Text se do evidence operací ani do auditu neukládá. Potvrzený náhled se spotřebuje. Opakování téhož OperationId a PreviewId vrátí uložený výsledek. Záměna náhledu vrátí OperationConflict. `Sent` dokládá zápis do spojení s herní službou. Zobrazení zprávy hráčům nelze ověřit. `Partial` znamená úspěch u části cílů. Při výpadku zkontrolujte jednotlivé cíle podle OperationId. Stav Accepted bez uloženého výsledku se po restartu změní na Unknown. Server oznámení automaticky neopakuje.

Výchozí rozsah zahrnuje všechny nenulové skupiny. Omezte jej pro roli například hodnotou `GameGroups__Roles__5=1,2` a pro účet pomocí `GameGroups__Operators__<GUID>=2,3`. V tomto příkladu má účet role 5 přístup pouze ke skupině 2. Použijte GUID operátora včetně pomlček. Omezení platí pro herní příkazy a čtení jejich výsledků. Přehled infrastruktury nadále vyžaduje services.read a je společný. Při vlastních seznamech oprávnění musí mít odesílatel i game.operations.read.own.

## Desktopový klient

Spusťte `dotnet out/desktop/4OpenAdmin.Avalonia.dll` nebo ze zdrojů `dotnet run --project Tools/4OpenAdmin/src/4OpenAdmin.Avalonia -c Release`. Použijte .NET 10 a grafické prostředí. Klient ověří server podle profilu a zobrazí formulář s účtem a heslem přímo v Avalonii. Případné MFA následuje ve druhém kroku. Prohlížeč ani volný místní port nepotřebuje. Bez nainstalovaného profilu zkouší pouze místní vývojový server. Při přechodu z konzole nejprve zadejte `disconnect`. Pro jednu osobu zůstává jedna relace.

Záložky zpřístupní služby, hledání, potvrzení oznámení a historii oznámení v aktuální relaci podle oprávnění. Poslední snímek zůstane při výpadku viditelný s časem pořízení, změny se zablokují. Po obnovení se klient znovu dotáže na neuzavřené operace. Po odhlášení lze výsledek znovu dohledat ručně podle uloženého OperationId.

## Změny v preview.2

- `TControl.Persistence` obsahuje databázový model, aktualizaci schématu a audit.
- `TControl.Security` ověřuje hesla a druhý faktor, řídí osobní relace a vyhodnocuje oprávnění.
- `TControl.Operations` zpracovává zápisy a obnovuje nedokončené operace. Wolverine volá handlery lokálně.
- `TControl.Host` propojuje moduly, OpenIddict, SignalR a OpenTelemetry. Server nabízí JSON i MessagePack. Nový klient standardně používá MessagePack.

**Přechod z preview.1** vyžaduje zastavení starého hostitele a zálohu databáze. Spusťte `dotnet TControl.Host.dll --init-db` s připojením k dosavadní samostatné databázi správy. Aktualizace doplní tabulky Audit, Dispatches a Factors, upraví registraci OpenIddict a zachová účty, nastavení i výsledky operací. Pokud najde jen část nových tabulek, skončí chybou. Před spuštěním produkčního serveru zaregistrujte druhý faktor operátorům a ověřte dostupnost stejných klíčů Data Protection při správě účtů i za běhu.

## Izolovaná zkouška

Následující příkazy se spouštějí v Bash z kořene repozitáře. Vyžadují .NET 10 SDK a platný lokální certifikát pro localhost, kterému důvěřuje klient i prohlížeč. Na podporovaných platformách lze použít `dotnet dev-certs https --trust`. Certifikáty v testech se vytvářejí jen pro daný běh.

```bash
dotnet test Servers/TControlSvr.Net/TControlSvr.slnx -c Release
dotnet test Tools/4OpenAdmin/4OpenAdmin.slnx -c Release
dotnet publish Servers/TControlSvr.Net/TControl.Host -c Release -o ./out/control
# Windows x64 se stejnou cílovou platformou pro přímé i nepřímé odkazy na TControl.Server
dotnet publish Servers/TControlSvr.Net/TControl.Host -c Release -r win-x64 --self-contained false -p:IsRidAgnostic=false -o ./out/control-win-x64
dotnet publish Tools/4OpenAdmin/src/4OpenAdmin.Console -c Release -o ./out/admin
dotnet publish Tools/4OpenAdmin/src/4OpenAdmin.Avalonia -c Release -o ./out/desktop
```

V prvním terminálu přejděte do adresáře s hostem. Vlastní heslo o 14 až 256 znacích zadejte do skrytého vstupu. Přihlášení podporuje 1 až 50 ASCII písmen, číslic nebo znaků `._@-`. Velikost písmen v přihlašovacím jménu nehraje roli.

```bash
cd out/control
umask 077
export DOTNET_ENVIRONMENT=Development
export ASPNETCORE_URLS=https://localhost:7443
export ConnectionStrings__LocalState="Data Source=$PWD/state.db"
dotnet TControl.Host.dll --init-db
read -rsp 'Heslo operátora: ' password
printf '%s\n' "$password" | dotnet TControl.Host.dll --create-operator alice 4
unset password
dotnet TControl.Host.dll
```

Ve druhém terminálu spusťte `dotnet out/admin/4OpenAdmin.Console.dll --server https://localhost:7443`. Otevře se systémový prohlížeč. Pro konzoli musí být návratový port `127.0.0.1:49174` volný. Klient ověřuje parametr state a používá Authorization Code s PKCE S256. Přístupový token platí 15 minut. Konzole a `AdminSessionV2.SignInAsync` zahájí obnovu po 85 % platnosti. Po obměně tokenu uzavřou starý WebSocket, obnoví původní relaci na novém spojení a stáhnou aktuální snímek. Obnovovací token je jen v paměti. Po osmi hodinách je třeba nové přihlášení. Při neúspěšné obnově klient relaci ukončí. Pro ověření souběhu použijte druhý osobní účet.

Bez herní databáze nebo konfigurace serverů je topologie prázdná. Na izolované instanci zkuste postupně `status`, `probe`, `autostart on`, `confirm PLAN_GUID`, `operation GUID`, `refresh`, `status` a `disconnect`. Hodnotu GUID nahraďte ID vypsaným před zápisem. Změna AutoStart je globální a může spustit nakonfigurované služby. V existujícím prostředí ji zkoušejte jen po schválení.

## Druhý faktor a oprávnění

Příkaz `dotnet TControl.Host.dll --enroll-mfa alice` spusťte v soukromém terminálu bez přesměrování nebo nahrávání výstupu. Zobrazenou adresu otpauth předejte jen vlastníkovi účtu. Do autentizační aplikace lze ručně zadat hodnotu `secret` z adresy a vybrat TOTP, SHA-1, šest číslic a interval 30 sekund. Při přihlášení zadejte jednorázový kód. Zajistěte správný čas na obou zařízeních. Starší nebo již přijatý krok se odmítne. Opětovné spuštění příkazu nahradí klíč a zneplatní staré relace.

V produkci se MFA vyžaduje ve výchozím nastavení. Pro vývoj je registrace volitelná. Po registraci musí daný účet zadávat kód vždy. Klíče TOTP jsou chráněny ASP.NET Core Data Protection. V produkci se svazek klíčů chrání certifikátem `Identity__EncryptionFile`. Při výměně certifikátu nebo přesunu na jiný server zachovejte možnost dešifrovat původní klíče. Klíče a certifikát bezpečně zálohujte odděleně od SQL databáze.

Oprávnění vyhodnocuje server u každého příkazu. Výchozí seznam pro každou roli lze omezit přes `Permissions__1` až `Permissions__7`. Například `Permissions__4=services.read,services.start,operations.read.own` umožní roli 4 číst stav, spouštět služby a dohledávat vlastní operace. Zastavení služby i změna AutoStart budou odmítnuty. Neznámé položky a pokusy o rozšíření nad základní práva role se ignorují. Pro vstup do relace musí zůstat `services.read`.

| Oprávnění | Výchozí role |
|---|---|
| `services.read` | 1 až 7 |
| `services.start`, `services.stop`, `services.reconnect` | 1 až 4 |
| `services.autostart.write`, `operations.read.own` | 1 až 4 |
| `deployment.preversions.read` | 1 a 2 |
| `audit.read` | 1 |
| `items.search`, `announcements.send.all` | 1 |
| `announcements.send`, `game.operations.read.own` | 1 až 5 |

## Účty a SQL Server

V2 má vlastní účty v tabulce Operators. Původní TOPLogin vrací pouze úroveň a v dostupných migracích chybí jeho tělo. Účty se automaticky nepárují ani nepřenášejí. Správce zřídí jeden účet každé osobě. `--disable-operator alice` deaktivuje účet a změní jeho bezpečnostní identifikátor. Každý požadavek kontroluje aktivní účet. Publikování událostí kontroluje příjemce při každé aktualizaci. Dosud vydané tokeny tím ztratí přístup.

SQL Server používá samostatnou prázdnou databázi s výchozím schématem dbo. `--init-db` vytvoří přes EF Core tabulky, nainstaluje pevnou proceduru `dbo.TOPLoginV2` z Accounts.cs a zaregistruje veřejného klienta OpenIddict. Při prvním spuštění převezme `Control:AutoStart`. Další spuštění uloženou hodnotu zachovají. Podporována je nová instalace a přechod z preview.1 až preview.6. Nepoužívejte ji nad herní databází ani sdílenou databází aplikací.

Procedura přijímá jediný parametr `@Login nvarchar(50)`. Vyhledá aktivní účet s platnou rolí pevným příkazem SELECT. Ověření hesla provede na serveru ASP.NET Core PasswordHasher s náhodnou solí a PBKDF2. Heslo se do SQL neposílá. V původní vrstvě TControl.Data se procedury vybírají z pevného seznamu. Poziční parametry zůstaly zachované. Tato změna nepokrývá případné dynamické SQL uvnitř původních procedur z databázové zálohy.

Pro běžnou službu oddělte přihlašovací údaje k databázi od účtu, který vytváří schéma a zřizuje operátory. Povolte spuštění TOPLoginV2, čtení Id, Role, Stamp a Enabled z Operators a potřebné operace nad tabulkami OpenIddict, Settings, Receipts, Outbox, Dispatches, GameReports, ServiceActionReports a ServiceHistoryIndex. Tabulka Factors potřebuje čtení a aktualizaci LastStep, Audit potřebuje čtení a vkládání záznamů. Běžný účet nepotřebuje oprávnění měnit schéma nebo zřizovat operátory. Omezte přístup k zálohám, hashům, certifikátům a konfiguraci. Do logů neukládejte těla požadavků, tokeny ani návratové URL s kódem.

## Správa kontejnerů v místním Dockeru

[Profil 4open](../../../docker-compose.admin.yml) zapíná `Control__DockerControl=true`. TControl komunikuje přes unixový socket `/run/4open/control.sock` ve svazku připojeném jen pro čtení. Přímý přístup k Docker Engine má pouze `control-helper`. Je to privilegovaný přístup k hostiteli. Svazek nesdílejte s dalšími službami. Pomocný proces běží bez sítě a s pevným projektem `4open`. Podporuje čtení stavu a příkazy `Start`, `Stop`, `Restart` jen pro `worldsvr` a `mapsvr`.

Restart vyžaduje současně `services.stop` i `services.start` a přístup ke skupině. Oprávnění `services.restart-policy.write` se týká nastavení místních procesů. Zásah do kontejneru zachová politiku restartu Dockeru. Pro [šetrné zastavení](https://docs.docker.com/reference/cli/docker/container/stop/) posílá pomocný proces `t=-1`. I po vypršení limitu klienta může Docker čekat na ukončení procesu.

## Provozní konfigurace

Pro jiné prostředí než Development nastavte následující hodnoty pomocí chráněné konfigurace. Klíče jsou uvedeny ve formátu proměnných prostředí.

| Klíč | Význam |
|---|---|
| `ASPNETCORE_URLS` | HTTPS adresa Kestrelu, například `https://control.example.org:7443` |
| `Kestrel__Certificates__Default__Path` a `Kestrel__Certificates__Default__Password` | Serverový certifikát HTTPS |
| `Identity__RequireMfa` | Vyžadovat registraci druhého faktoru u všech účtů |
| `Identity__KeyDirectory` | Trvalý soukromý adresář pro Data Protection, společný pro nástroje a službu |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Volitelná adresa důvěryhodného OTLP kolektoru |
| `Identity__Issuer` | Pevná veřejná HTTPS adresa vydavatele v kořeni hostitele |
| `Identity__SigningFile` a `Identity__SigningPassword` | Podpisový PFX s privátním klíčem |
| `Identity__EncryptionFile` a `Identity__EncryptionPassword` | Samostatný šifrovací PFX s privátním klíčem |
| `ConnectionStrings__ControlState` | Vyhrazená SQL Server databáze správy s ověřeným TLS |
| `Control__Db__GlobalConnectionString` | Volitelná herní databáze TGlobal_gsp pro topologii, události a předverze |
| `Control__ProcessStateDirectory` | Trvalá soukromá cesta pro evidenci procesů, na Linuxu režim 0700 |

V Development lze použít SQLite přes `ConnectionStrings__LocalState` a dočasné klíče OpenIddict. Pro zachování platných tokenů po restartu nastavte také v Development obě dvojice `Identity__SigningFile`, `Identity__SigningPassword` a `Identity__EncryptionFile`, `Identity__EncryptionPassword`. Při nastavení jen jedné cesty hostitel odmítne spustit službu. [Místní Docker](../../../Tools/4OpenAdmin/docs/README.md#místní-docker-pro-4openadmin-ve-windows) připravuje a uchovává certifikáty samostatně.

SQL Server má při současném nastavení přednost. Další volby `Control` včetně PeerTls pro World a Map jsou v [dokumentaci serveru](../README.md). U relativních cest zkontrolujte pracovní adresář hostitele. Používejte pro spravované procesy samostatné nastavení tajných hodnot.

## Audit a diagnostika

Příkaz `audit` zobrazí posledních 25 záznamů. `GetAuditAsync` umožňuje vyžádat 1 až 100 záznamů. Ukládají se ověření účtu, správa účtů, výměna a obnova tokenů, volání administrátorského rozhraní včetně odmítnutí, odpojení a změny výsledků operací. Stav Handled vyjadřuje zpracování volání. Zda operace uspěla, určuje samostatný výsledek operace. Při lokální správě účtů je u akce uveden cílový účet. Přístup k příkazové řádce spravujte a auditujte také v operačním systému. Audit nepokrývá původní TCP, přímé zásahy do SQL ani síťová odmítnutí před vstupem do aplikace. Zajistěte vlastní archivaci a sledování růstu tabulky.

OpenTelemetry používá název `FourOpen.TControl` pro aktivity a metriky. Měří počty spojení, volání a jejich dobu, problémy při aktualizaci snímků a nejisté operace nalezené při obnově. Metrika `tcontrol.service.phase` sleduje dobu autorizace, přípravy handleru, čekání na zápis a uložení do SQL. `tcontrol.service.queue` měří dobu ve frontě v milisekundách. Bez nakonfigurovaného OTLP cíle se data mimo proces neposílají.

## Chování při výpadku

Fronta je sériová a má nejvýše 32 položek. Do 30 sekund od přijetí musí začít provedení. Před účinkem server ověří oprávnění, epochu, stav a identitu cíle i rozsah skupiny. Zahájené zastavení používá nakonfigurovaný limit procesu s rezervou 30 sekund. Při obnově se nezahájený pokyn ze staré epochy odmítne. Starší položka bez plánu vrátí PreviewRequired. Zahájená operace s neznámým výsledkem vrátí Unknown. Nespouští se znovu. SQL a soubory nastavení nemají společnou transakci.

- Druhé přihlášení stejné osoby vrátí `AlreadyLoggedIn`. Po výpadku zůstává relace rezervována 30 sekund. Obnova používá původní ID, stejnou identitu a jednorázový náhodný doklad. Server drží jeho otisk. Odhlášení rezervaci ruší. Po restartu hostitele je potřeba nová relace.
- SignalR přenáší dotazy a události. Wolverine volá lokální handlery zápisů. AutoStart používá revizi, jedinečnou dvojici operátor a OperationId a jednu transakci pro nastavení, výsledek a oznámení. Při souběhu získá vítěz Applied a druhý zápis Rejected s VersionConflict. Projekce se aktualizuje přibližně jednou za sekundu a může sloučit změny do posledního stavu. Po restartu nový snímek pokrývá neodeslané změny.
- Příkazy `start ID`, `stop ID` a `reconnect ID` přijímají číselné ID služby. Výsledek Accepted znamená přijetí. Konečný stav zjistíte přes `operation GUID`. Reconnect potvrzuje pokyn k uzavření existujícího spojení, připojení ověřte ve stavu služby. Při přerušení operace nebo restartu může být výsledek Unknown. Zkontrolujte skutečný stav před novým příkazem. Klient neopakuje zápisy automaticky.
- Při výpadku klienta je `LiveSnapshot` prázdný. Po obnově přijde nový snímek. Pro automatizaci si volající ukládá vlastní OperationId před odesláním. Konzole ho vypíše. V2 neprovádí automatický návrat na TCP.

## Přechod a ověření

Zastavte přijímání změn a dokončete operace původního správce. Zálohujte jeho stav. Na Linuxu přejděte se zastavenými službami na stejnou verzi lokálního protokolu v TControl, Login, World, Map a Patch. Hodnota StartedUtc v linuxovém záznamu nyní obsahuje čas vzniku procesu v taktech jádra spolu s BootId. Starší živý proces bez ověřitelného záznamu správce odmítne převzít. Ověřte nastavení AutoStart před inicializací a zachovejte individuální zákazy restartu. Při návratu ke staré verzi nejdříve zastavte nový host, vyřešte nejisté operace a slaďte konfiguraci. Původní TCP server má oddělené přihlášení a nastavení.

Automatické testy zahrnují Kestrel s certifikátem platným pouze pro test, formulář s ochranou CSRF, PKCE, WebSocket, výpadek spojení, souběh, revokaci, SQL parametry a simulovaný stav po pádu. Testy používají SQLite a generování SQL příkazů bez připojení. Volitelné testy potřebují `TCONTROL_TEST_STATE` pro inicializovanou testovací databázi správy a `TCONTROL_TEST_GLOBAL` pro testovací TGlobal_gsp.

Pro integrační běh s reálným SQL Serverem nastavte `TCONTROL_TEST_SQL_SANDBOX` na připojení k izolovanému vývojovému serveru s právem vytvářet databáze. Test vytvoří databázi s náhodným názvem TControlTest_ a po dokončení ji odstraní. Připojení nezapisujte do repozitáře. Pro zátěžovou zkoušku nastavte také `TCONTROL_LOAD_SECONDS` na délku měření v sekundách. Hodnota 60 spustí minutovou zkoušku, hodnota 86400 celodenní běh. Test používá 20 měřených osobních relací, 200 simulovaných služeb v paměti, skutečný WebSocket a SQL audit. Po měření snímků test vloží do izolované databáze 100 000 syntetických událostí a změří 200 čtení první stránky auditu ve 20 relacích po zahřátí. Cíl P95 je pod jednou sekundou. Spouštějte nad samostatným serverem s dostatkem prostoru pro audit.

Volitelné `TCONTROL_TEST_SLOW_STOP=1` prodlouží ukončování testovacího procesu Worldu na čtyři minuty s limitem 300 sekund. Test ověří i částečný výsledek po simulované chybě zápisu restartu Map a samostatnou opravu.

```bash
dotnet test Servers/TControlSvr.Net/TControl.Host.Tests -c Release --filter FullyQualifiedName~SqlServerRoundTrip --logger "console;verbosity=detailed"
```

Tento náhled pokrývá ovládání služeb, vyhledání předmětu a oznámení. Přenos ostatních GM příkazů, úprav herních událostí, publikování verzí a uploadu zůstává v původním administračním API. Přepnutí produkčních klientů, ověření pod Windows, celodenní zátěžová zkouška a test s reálnými herními službami patří k dalším etapám migrace.
