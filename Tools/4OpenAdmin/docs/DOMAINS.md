# 4OpenAdmin 0.6.3 · Od konzole přes instanci ke službě

Jedno okno spravuje jednu přihlášenou instanci. Nejvyšší úrovní navigace je provozní konzole. O úroveň níž je přehled přihlášené instance. Jinou instanci otevřete v dalším 4OpenAdminu. Změnu cíle v aktuálním okně provádějte odhlášením.

## Kam přejít

- **Provozní konzole** se otevře po přihlášení s přístupem ke sledování služeb. Vlevo je **Ovládací panel** se službami podle herního serveru. Výběrem služby omezíte živý výpis na její události a zobrazíte dostupné možnosti správy. Přes **Spravovat** zkontrolujete dopad zásahu před potvrzením. Výsledek můžete sledovat přímo ve výpisu nebo otevřít **Průběh**. Přes **Detail služby** zobrazíte stav, výkon a závislosti. Volba **Celá instance** obnoví společný výpis. **Historie zásahů** otevře záznamy dostupné přihlášenému účtu. **Přehled služeb** vede na tabulku s řazením a topologií.
- **Instanci** otevřete kliknutím na její název vpravo nahoře na konzoli, v drobečkové cestě nebo přes **Nástroje › Přehled instance**. Ukazuje počet hráčů, dostupné herní servery, společné služby a zkratku do infrastruktury. Pokud narazí na problém, nabídne v záhlaví přechod k jeho ověření.
- **Herní servery** zobrazí skupiny s Worldem. Vyberte například **Lapiris**. Pod server patří jeho přehled, kanály, herní mapy a služby. Ze zvoleného kanálu přejdete na službu podle čerstvé registrace ve Worldu. U herní mapy uvidíte přiřazení z konfigurace. Jedna mapová služba může obsluhovat více kanálů.
- **Společné služby** zahrnují přihlášení, aktualizace a herní záznamy. Jsou dostupné i bez viditelného Worldu, pokud má operátor přístup ke skupině 0.
- **Infrastruktura** patří přímo pod instanci. Z přehledu pokračujte na **Výkon**, **Procesy**, **Úložiště** nebo **Síť**. Procesy vycházejí ze stavu sledovaných služeb. Z řádku otevřete příslušnou službu. Údaje CPU a paměti platí pro systém viditelný agentovi, nikoli jednotlivé procesy.
- Nabídka **Nástroje** obsahuje všechny služby, diagnostiku, dohled agenta, předměty, oznámení, operace a bezpečnost podle oprávnění. Najdete zde také AutoStart a odhlášení. Změny provozu vyžadují náhled a potvrzení.

## Práce s výpisem

V konzoli se od přihlášení zaznamenávají změny spojení s Orchestrátorem a agentem, stavy služeb, režimy obnovy a údržby, registrace Map a průběh vlastních zásahů. U kontrol se použije čas měření, pokud je k dispozici. Pozdě doručená hlášení se připojí na konec. Výpis používá místní čas. Údaje pocházejí z monitoringu a zpráv o zásazích, interní logy jednotlivých procesů se nestahují.

- **Ctrl+F** zaměří hledání. Volba **Jen potíže** ponechá upozornění a chyby. Klávesou Esc zrušíte hledání a dalším stisknutím výběr služby.
- **Pozastavit** zastaví posun. Nové zprávy přibývají na pozadí a ve spodní liště vidíte jejich počet. Volba **Pokračovat** obnoví aktuální výpis. Posun kolečkem nahoru výpis také pozastaví.
- **Kopírovat** vloží do schránky označený text nebo celý zobrazený výpis. Před sdílením zkontrolujte názvy služeb a instancí.
- **Vyčistit výpis** odstraní všechny řádky konzole v této relaci, včetně odfiltrovaných. Historie zásahů zůstane zachovaná.
- Konzole uchovává v paměti posledních 1 500 řádků. Při odhlášení nebo změně rozsahu přístupu se výpis vyčistí. K ověření dřívějšího zásahu použijte [historii operací](REMOTE-CONTROL.md).

## Cesta a historie

Příklad cesty nad detailem je **Provozní konzole › Praha-01 › Herní servery › Lapiris › Služby › Mapová služba 1**. Služba má stejné umístění při vstupu z kanálu, mapy, procesů, hledání i zvonečku. Společná služba patří přímo pod **Provozní konzole › Praha-01 › Společné služby**. U dlouhé cesty otevřete celou hierarchii tlačítkem **···**. Fajfka označuje aktuální místo.

| Ovládání | Výsledek |
|---|---|
| Ikona konzole na začátku cesty, logo, `Alt+Home` nebo `F12` | Návrat k výpisu včetně vybrané služby a filtrů |
| Název instance | Přehled přihlášené instance |
| `Esc` v přehledu instance bez otevřeného panelu | Návrat do konzole |
| Rodič v cestě nebo `Alt+↑` | Přímý přechod na nadřazený pohled |
| Šipky nebo `Alt+←` a `Alt+→` | Návrat podle historie nebo krok vpřed |
| `Ctrl+F` v přehledu a službách | Hledání ve všech službách |
| `Esc` | Zavření otevřené nabídky, upozornění či náhledu zásahu |

Po otevření služby z Kanálu 2 vás **Zpět** vrátí na Kanál 2. Po vstupu z Procesů uvidíte v záhlaví služby **Zpět · Procesy**. Zvolená záložka služby se zapamatuje bez přidávání dalších kroků. Nová odbočka zruší větev vpřed. Přihlášením začne nová historie. Při ztrátě přístupu aplikace vynechá nepřístupný cíl. Pokud vybraná služba zmizí, otevřete seznam a vyberte jinou službu.

Aktivní problémy otevřete v záhlaví instance. Přečtení zprávy ve zvonečku ani změna serveru nevyřeší příčinu. Při neúplných nebo starých registracích aplikace označí stav kanálů za neověřený. V pohledu **Procesy** sledujte zvlášť spojení se službou a stav procesu. Připojení samo nepotvrzuje běh procesu na stroji agenta.

## Jak číst údaje

Počet hráčů se sčítá jednou za každý viditelný World. Při chybějícím, nejednoznačném nebo zastaralém údaji zůstane celkový počet neznámý. Ostatní dostupné servery si ponechají své počty. Kanály, mapy ani spojení na přihlašovací službě se nepřičítají.

Měření systému jsou platná nejvýše pět sekund podle času Orchestrátoru. Pomlčka znamená nedostupný údaj. Grafy se tvoří během relace v paměti klienta, u systému z posledních deseti minut načtených měření. Úložiště ukazuje datový svazek agenta. Síť zahrnuje aktivní rozhraní viditelná agentovi mimo místní smyčku. Databázový dohled, seznam hráčů ani spotřeba prostředků jednotlivých procesů nejsou součástí tohoto měření.

## Nasazení a API

Pro 0.6.0 aktualizujte hostitele a spusťte `--init-db`. Pro [vzdálené ovládání](REMOTE-CONTROL.md) aktualizujte také agenta, pomocné služby a klienta. Zachovejte identity, konfiguraci a deník každé instance.

| Konzole V2 | Klient | Dotaz hostitele 0.5.5 |
|---|---|---|
| `overview` | `IInstanceReader.GetInstanceOverviewAsync` | `GetInstanceOverview` vrací identitu, inventář a verze |
| `infrastructure` | `IInfrastructureReader.GetInfrastructureAsync` | `GetInfrastructure` čte stav agenta a krátkodobá měření |
| `instance` | `IInstanceReader.GetInstanceAsync` | `GetInstance` vrací dosavadní společný snímek |

Dotazy jsou svázány s přihlášenou relací. Vyžadují `services.read`, `agents.read`, přístup ke skupině 0 a k vybrané instanci. Viditelnost herních serverů se kontroluje zvlášť. Bez oprávnění pro agenta lze dál sledovat povolené servery. Při spojení s hostitelem 0.5.4 klient využívá původní společný snímek. Starší relace bez podpory `GetInstance` neposkytnou měření systému.

## Ověření po aktualizaci

1. Přihlaste se do vybrané instance a porovnejte její název s výstupem `overview`. Na druhé instanci ověřte odlišné ID.
2. Vyberte herní server a kanál. Otevřete příslušnou službu a šipkou zpět se vraťte na vybraný kanál.
3. Z instance přejděte na Infrastrukturu. Porovnejte časy měření s výstupem `infrastructure`. Při přerušení hlášení musí živá čísla zmizet. Po obnově vyčkejte na dvě měření.
4. S účtem bez práva zasahovat ověřte, že zůstaly dostupné pouze povolené skupiny a operace.
