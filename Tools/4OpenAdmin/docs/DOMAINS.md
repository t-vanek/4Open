# 4OpenAdmin · Provozní konzole

Jedno okno spravuje jednu přihlášenou instanci. Název prostředí najdete vedle loga. Pro změnu účtu nebo instance použijte **Odhlásit se**. Pokud účtu chybí oprávnění `services.read`, aplikace vysvětlí omezení a umožní odhlášení.

Po přihlášení terminál zobrazí služby po skupinách a průběžně doplňuje změny. Příkaz `help` zobrazí skupiny příkazů a `help --all` vypíše jejich obsah. Samostatné obrazovky služeb, vyhledávání předmětů, odesílání oznámení a správy účtů byly z desktopu odebrány. Příkazy pro předměty, oznámení a účty zatím nejsou součástí tohoto terminálu.

## Terminál instance

Pod poslední zprávou zadejte příkaz a stiskněte Enter. Příkazy, parametry i provozní výpis jsou anglicky. Na velikosti písmen nezáleží. **F1** dočasně zobrazí nápovědu bez změny rozepsaného příkazu a historie, **Tab** prochází dostupné návrhy, **Shift+Tab** se vrací zpět. Po překlepu můžete příkaz rovnou opravit. Část příkazu napište před stiskem **Ctrl+R**. Opakovaným stiskem projdete starší shody a **Esc** vrátí původní text. Šipkami nahoru a dolů procházíte posledních 50 příkazů včetně návratu k rozepsanému textu. Příkaz obnoví živý výpis a ukončí hledání.

### Nápověda

| Zadání | Výsledek |
| --- | --- |
| `help`, `help --sections` | Skupiny příkazů viditelné pro aktuální účet. Samotné `help` přidá příklady použití. |
| `help --categories` | Seznam kategorií podle skupin |
| `help --section monitoring` | Kategorie a popisy příkazů v jedné skupině |
| `help --category services` | Popisy příkazů dané kategorie |
| `help services` | Detail samotného příkazu `services` |
| `help --find map`, `help --find "response times"` | Hledání v názvech, popisech a klíčových slovech |
| `help --all` | Všechny viditelné příkazy s popisy |
| `commands` | Stručný přehled právě použitelných příkazů jako při stisku **F1** |

Po zadání `help --section ` nebo `help --category ` použijte **Tab**. Skupina příkazů určuje obsah nápovědy. Volba `--group` nadále určuje herní skupinu, například v příkazu `status map 02 --group lapiris`. Filtry nápovědy používejte jednotlivě. U vstupu `restart map 2 --g` doplní **Tab** herní skupinu dostupnou pro daný zásah. Zachová číslo `2` a název s mezerami uzavře do uvozovek.

Nápověda skrývá příkazy bez oprávnění nebo podpory serveru i prázdné skupiny. U dočasně nedostupné akce zobrazí `Unavailable` s důvodem. **Tab** a **F1** nabízejí pouze použitelné příkazy. Během prohlížení nápovědy dál běží platnost náhledu. Po vypršení platnosti zmizí nabídka `confirm`. Otevřený náhled můžete zrušit pomocí `cancel`. Pokud předchozí zásah ještě čeká na výsledek, použijte `operations --pending` nebo `verify`.

Příkaz `check patch` vyžaduje jedinou cílovou službu Patch s připojeným Agentem. Podrobnosti o překážce zobrazí `help check`. Pro systémový graf `monitor --history 1h` potřebujete přístup k měření infrastruktury. Historii viditelné služby, například `monitor map 2 --history 1h`, lze zobrazit i se samotným oprávněním `services.read`.

### Přehled příkazů

| Příkaz | Výsledek |
| --- | --- |
| `monitor`, `monitor infrastructure`, `monitor services` | Živý přehled, samotná infrastruktura nebo služby |
| `monitor maps --group lapiris`, `monitor map 02`, `monitor world 01`, `monitor login`, `monitor patch`, `monitor tlog` | Všechny Mapy vybrané skupiny nebo detail služby s odezvou a dostupnými statistikami |
| `monitor --group lapiris --problems --compact` | Jeden řádek na každou službu mimo stav READY ve vybrané skupině |
| `monitor maps --sort players --interval 5s` | Mapy od nejvyššího počtu hráčů, běžná obnova po pěti sekundách |
| `monitor infrastructure --history 1h`, `monitor map 02 --history 15m` | Grafy systému nebo konkrétní služby s průměrem a maximem |
| `overview`, `infrastructure` | Jednorázový souhrn systému a služeb nebo pouze systému |
| `cpu`, `memory`, `disk`, `network`, `uptime` | Vytížení CPU, využití RAM, svazek Agenta, přenosové rychlosti nebo doba běhu systému |
| `latency --sort desc`, `connections --sort asc` | Řazení podle odezvy nebo počtu relací. U obou lze vynechat řazení nebo zvolit `asc` či `desc`. Chybějící údaje jsou vždy poslední. |
| `dependencies`, `dependencies world 01` | Kontroly závislostí dostupných služeb nebo jednoho cíle |
| `registrations`, `issues` | Registrace Map ve Worldech nebo služby mimo stav READY |
| `issues --critical` | Služby ve stavu FAILED nebo zastavené mimo údržbu |
| `restarts` | Posledních 20 vlastních operací Restart v relaci včetně neúspěšných. Vyžaduje přístup k historii operací. |
| `restarts --failed --last 10`, `restarts --pending --since 1h` | Výsledky včetně zamítnutých restartů nebo čekající požadavky. Čas se počítá od odeslání. |
| `status`, `status agent`, `status orchestrator`, `status map 02` | Souhrn instance nebo vybraného cíle včetně provozních problémů |
| `services` | Dostupné služby s názvy použitelnými v příkazech |
| `players` | Celkem podle Worldů a rozpis podle služeb. Stejní hráči se mohou objevit na Worldu i na Mapě. |
| `health`, `health world 01` | Přehled výjimek. Pro konkrétní službu zobrazí proces a odezvu, pro Mapu také registraci. Příkaz `health agent` doplní stáří hlášení a dostupnost měření. |
| `check patch` | Orchestrátor požádá agenta o novou kontrolu procesu Patch. Terminál dohledá výsledek podle ID. Vyžaduje oprávnění ke kontrole. |
| `start map 02` | Náhled spuštění zastavené služby |
| `stop map 02` | Náhled zastavení běžící služby |
| `restart world 01 --group lapiris` | Náhled restartu a dopadu na související služby |
| `confirm <code>` | Potvrzení aktuálního náhledu osmimístným kódem z výpisu |
| `cancel` | Zrušení náhledu před odesláním |
| `operations`, `operations --pending`, `operations --failed --last 10`, `operations <id>` | Zásahy a kontroly Patch v relaci, standardně posledních 20. Parametr `--failed` zahrnuje i omezený a neověřený provoz. Zadáním ID otevřete podrobnosti. |
| `verify [id]` | Načtení výsledku posledního nebo zadaného zásahu z Orchestrátoru bez opakování pokynu |
| `log`, `log map 02 --level warn --last 50 --since 10m --find "registration"` | Celý výpis nebo kombinace filtrů nad událostmi relace |
| `clear` nebo **Ctrl+L** | Skrytí předchozích řádků. Obnovíte je příkazem `log`. |
| `history` | Poslední zadané příkazy bez potvrzovacích kódů |

Příkaz `monitor` aktualizuje přehled na místě. **F8** pozastaví nebo obnoví zobrazení, **Esc** vrátí výpis událostí. Nový příkaz, vyhledávání ve výpisu nebo otevření možností exportu ukončí monitor. Průběžná měření nezaplňují historii. Pro záznam do výpisu použijte `overview`. Volby `--group`, `--problems` a `--sort players` u samotného `monitor` přepnou na seznam služeb. Volba `--interval` přijímá celé sekundy od `1s` do `60s` a řídí překreslení. Změny stavu, ztráta spojení a vypršení platnosti systémového měření se projeví už při následující aktualizaci. Při změně oprávnění se vyčistí i pozastavený výpis.

Detail služby standardně zobrazuje posledních 15 minut. Pro detail, infrastrukturu nebo kombinovaný přehled lze zvolit `--history` od `1m` do `60m` nebo `1h`. Grafy nelze kombinovat s `--compact`. Čas běží zleva doprava. Mezery označují chybějící měření, která se do průměru ani maxima nezapočítají. Nula je platné měření. Grafy používají pouze dostupné vzorky aktuální relace. Systémová historie se plní při čtení infrastruktury. Po odhlášení se historie grafů neuchovává.

[Infrastruktura](INFRASTRUCTURE.md) vyžaduje kromě `services.read` také `agents.read`, skupinu 0 a podporu měření. Při živém sledování se klient dotazuje nejvýše jednou za dvě sekundy. Údaje popisují prostředí viditelné Agentovi. V kontejneru mohou CPU a RAM odpovídat celému hostiteli. Svazek je ten, na kterém má Agent deník nebo aplikaci. Pomlčka značí nedostupnou hodnotu. Pokud infrastruktura není dostupná, služby lze dál sledovat přes `monitor services`.

Pro služby použijte `world 01`, `map 02`, `login`, `patch` nebo `tlog`. Zápisy `map 2` a `map 02` jsou rovnocenné. Při shodě ve více skupinách doplňte `--group lapiris` nebo `--group "New Realm"`. Každý zásah vyžaduje jednoznačný cíl i při aktivním filtru. Jiný příkaz kromě `help` a jeho zkratky `commands`, změna cíle nebo vypršení platnosti náhled zruší. Pro `verify` a `operations` použijte prvních osm znaků ID zásahu nebo celé ID.

Filtr `log` můžete omezit také na `agent` nebo `orchestrator`. Úroveň `warn` zahrnuje i chyby, `error` vybere jen chyby. Časové okno zadejte v minutách nebo hodinách, například `--since 1h`. Volba `--last` počítá odpovídající události. Odpovědi na nové příkazy zůstanou viditelné. Příkaz uvede počty výsledků a uložených událostí i při nulové shodě. Po `clear` prohledá každý nový příkaz `log` opět celou uloženou historii.

Spodní lišta ukazuje připojení, počet služeb v provozu, počet hráčů a počet služeb k prověření. Počty hráčů pocházejí z Worldů. Při chybějících měřeních se místo součtu zobrazí pomlčka. Při výpadku se zobrazí čas posledního živého snímku. Lišta při náhledu ukáže zbývající čas a **Esc Cancel**. Když je otevřené hledání, nápověda či detail řádku, **Esc Close** nejdřív zavře tento prvek. Kód platí pouze pro daný plán. Chybný kód náhled zruší. Nový kód získáte zopakováním příkazu pro náhled. Zásah po odeslání dostane vlastní ID. Celé ID najdete v detailu řádku.

## Jak číst výsledek

Příkaz `verify` uvádí zvlášť `Execution` a `Verification`. Hodnota `COMPLETED` potvrzuje provedení pokynu. Teprve `READY` potvrzuje dostupnost služby. Po zastavení očekávejte `STOPPED`. Řádek `Duration` měří čas od přijetí do uvedené kontroly nebo dokončení. Příkaz `operations <id>` zobrazí i jednotlivé kroky.

| Stav | Význam |
| --- | --- |
| `READY` | Služba odpovídá a konzole neeviduje problém |
| `RUNNING` | Proces běží, provoz zatím není ověřený |
| `PENDING` | Zásah nebo ověření probíhá |
| `DEGRADED` | Omezený provoz, například chybí registrace Mapy |
| `STOPPED` | Proces je zastavený |
| `FAILED` | Výpadek nebo neúspěšné ověření |
| `UNKNOWN` | Chybí aktuální informace |

Pokud se Mapa po restartu nepřihlásí, výpis upozorní na Mapu i její World. Číslo ve spodní liště udává počet dotčených služeb. Nové ověření nebo platné novější měření může problém vyřešit. Výsledek původního zásahu zůstane v historii.

Kontrola `check patch` vypisuje krátké ID i u čekajícího požadavku. Zastavený proces se označí `[WARN]` a v historii `STOPPED`. Selhání měření se označí `[ERROR]`. Filtr `operations --failed` zahrnuje oba případy k prověření. Dokud nepřijde novější měření, zpráva o zastaveném procesu má přednost před dřívějším údajem o běžícím procesu. Kontroly Patch jsou v konzoli dohledatelné po dobu uchování událostí relace.

## Práce s výpisem

V konzoli se od přihlášení zaznamenávají změny spojení s Orchestrátorem a agentem, stavy služeb, režimy obnovy a údržby, registrace Map a průběh vlastních zásahů. U kontrol se použije čas měření, pokud je k dispozici. Pozdě doručená hlášení se připojí na konec. Výpis používá místní čas. Údaje pocházejí z monitoringu a zpráv o zásazích, interní logy jednotlivých procesů se nestahují.

- Každá událost uvádí čas, značku jako `[WARN]`, službu a zprávu. Když po restartu Worldu chybí registrace Mapy, událost najdete u obou služeb. **Celý zásah** u vybraného řádku otevře události stejné operace napříč službami. Do hledání se vloží její ID.
- **Ctrl+F** zaměří hledání. Vedle hledání přepnete filtr **Warnings only** a přes **Output…** otevřete možnosti výpisu. Změna filtru skryje starší příkazy a odpovědi. Nové příkazy a odpovědi vidíte i při aktivním filtru. Esc nejdřív zavře možnosti výpisu nebo detail řádku, poté ruší hledání, náhled nebo filtr.
- **F8 Pause** zastaví posun výpisu. Během náhledu zásahu je pauza vypnutá. Nové zprávy přibývají na pozadí a ve spodní liště vidíte jejich počet. Volba **F8 Resume** obnoví aktuální výpis. Počítají se přírůstky odpovídající filtru. Posun kolečkem nahoru nebo výběr řádku výpis také pozastaví. Stav služeb a průběh zásahu se dál aktualizují.
- **Ctrl+Shift+E → Kopírovat** zkopíruje označený text z detailu, vybrané řádky nebo celý zobrazený výpis. V nabídce **Output…** uložíte všechny zobrazené události do TXT nebo JSON. Před sdílením zkontrolujte názvy služeb a ID zásahů.
- **Ctrl+Shift+E → Vyčistit výpis… → Vyčistit vše** odstraní všechny řádky konzole v této relaci, včetně odfiltrovaných. Historie zásahů zůstane zachovaná.
- Konzole uchovává v paměti posledních 1 500 řádků. Při odhlášení nebo změně rozsahu přístupu se výpis vyčistí. K ověření dřívějšího zásahu použijte [historii operací](REMOTE-CONTROL.md).

## Ověření po aktualizaci

1. Ověřte název instance, výpis `services` a dostupné příkazy pod `help`.
2. Přepněte filtr upozornění a zkontrolujte, že `Ctrl+F` vyhledává v konzoli. Přes `Esc` se vraťte k příkazovému řádku.
3. Na testovací instanci ověřte náhled zásahu a zrušte ho příkazem `cancel`. Zkontrolujte, že se žádný zásah neodeslal.
4. Po odebrání `services.read` ověřte vyčištění výpisu a možnost odhlášení. Po obnovení práva se znovu zobrazí konzole.

## Nasazení a API

Pro 0.6.0 aktualizujte hostitele a spusťte `--init-db`. Pro [vzdálené ovládání](REMOTE-CONTROL.md) aktualizujte také agenta, pomocné služby a klienta. Zachovejte identity, konfiguraci a deník každé instance.

| Samostatný klient CLI V2 | Klient | Dotaz hostitele 0.5.5 |
|---|---|---|
| `overview` | `IInstanceReader.GetInstanceOverviewAsync` | `GetInstanceOverview` vrací identitu, inventář a verze |
| `infrastructure` | `IInfrastructureReader.GetInfrastructureAsync` | `GetInfrastructure` čte stav agenta a krátkodobá měření |
| `instance` | `IInstanceReader.GetInstanceAsync` | `GetInstance` vrací dosavadní společný snímek |

Dotazy jsou svázány s přihlášenou relací. Vyžadují `services.read`, `agents.read`, přístup ke skupině 0 a k vybrané instanci. Viditelnost herních serverů se kontroluje zvlášť. Bez oprávnění pro agenta lze dál sledovat povolené servery. Při spojení s hostitelem 0.5.4 klient využívá původní společný snímek. Starší relace bez podpory `GetInstance` neposkytnou měření systému.
