# Plán vývoje 4OpenAdmin

[Stav vydané verze](README.md) · [Architektura](ARCHITECTURE.md) · [Rozhodnutí](DECISIONS.md)

Poslední popsaná verze desktopu je [0.1.10](../../../PATCHNOTES.md#4openadmin-0110). Následující pořadí je doporučení. Rozsah 0.1.11 a termín vydání jsou otevřené.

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

## Další vývoj závislostí

Nejdřív ověřte, jak dnes World eviduje registraci Mapy, jak pozná její zánik a které informace lze spolehlivě spojit s aktuálním připojením. Teprve podle zjištění navrhněte rozšíření telemetrie.

- Rozlišit potvrzenou registraci, výslovně zjištěnou chybějící registraci a chybějící důkaz. Ověřit pozdní odpověď, restart Worldu, nové připojení Mapy a hostitele bez nových dat.
- Porovnat doporučení systému s pozorovaným provozem včetně cyklů, chybějících služeb, údržby a návratu po výpadku.
- Před případným vynucováním pravidel rozhodnout, jak se zachová ruční zásah, AutoStart, audit a návrat k původnímu chování. Do té doby zůstává vyhodnocení poradní.

## Další migrace z Happy

1. Aktualizovat [inventuru preview.5](4OpenAdmin-stav-migrace-preview5.csv) porovnáním původních operací s kontrakty, hostitelem, konzolí a desktopem. Každou vrstvu posuzovat zvlášť.
2. Ověřit stránkování předverzí nad reprezentativní vývojovou databází TGlobal a poté zvážit obrazovku v Avalonii.
3. Určit pořadí správy účtů a MFA, moderace hráčů, časových plánů a herních událostí. Přihlášení s MFA už desktop podporuje.
4. Samostatně vyhodnotit specializované herní příkazy, distribuci souborů a aktualizace. Velopack zůstává možností k posouzení.
5. Před vyřazením starého rozhraní ověřit kompatibilitu, reálnou topologii, dlouhodobý běh, audit a návrat k předchozí verzi. [Návod hostitele](../../../Servers/TControlSvr.Net/TControl.Host/README.md#přechod-a-ověření) popisuje i nastavení 24hodinového testu.
