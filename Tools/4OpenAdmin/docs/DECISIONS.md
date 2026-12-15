# Rozhodnutí pro vývoj 4OpenAdmin

[První spuštění](README.md) · [Architektura](ARCHITECTURE.md) · [Otevřené otázky](ROADMAP.md)

Tato rozhodnutí popisují chování ve verzi 0.1.10. U každého je uveden důvod a důsledek, který je užitečné při změnách ověřit. Pokud se rozhodnutí změní, uveďte novou verzi, důvod a dopad na kompatibilitu.

## 1. Desktop v C# a Avalonii

**Rozhodnutí.** 4OpenAdmin používá .NET 10 a Avalonii. Pro nový vývoj správy služeb používáme tento projekt. Dřívější varianty Happy slouží při dohledávání původních funkcí a kompatibility.

**Důvod a ověření.** Správce má zůstat v jednom grafickém prostředí od přihlášení po výsledek zásahu. Přihlášení, MFA i chyby se zobrazují v aplikaci. Při změnách použijte [vizuální pravidla 4Open](../src/4OpenAdmin.Avalonia/STYLE.md) a ověřte malé okno, klávesnici i skutečný obsah hlášek. Konzole má vlastní přihlašovací tok.

## 2. Důvěryhodné prostředí a osobní účet

**Rozhodnutí.** Aplikace načítá povolené profily, kontroluje identitu serveru a následně žádá přihlašovací údaje. Při nedostupnosti vybraného prostředí se sama nepřepne do jiného. Čtení, povolené změny a události sdílejí jednu osobní relaci.

**Důvod a ověření.** Správce nemusí ručně zadávat IP ani sdílet účet. Zásah je přiřazen konkrétnímu operátorovi. Ověřte chybný profil, nedostupný server, účet pouze se čtením a odebrání oprávnění. Skrytí tlačítka v UI samo o sobě nezajišťuje ochranu. Rozsah akcí a skupin kontroluje hostitel. Viz [Discovery](../DISCOVERY.md) a [testy oprávnění](../../../Servers/TControlSvr.Net/TControl.Host.Tests/PolicyTests.cs).

## 3. Typované kontrakty a oddělená data správy

**Rozhodnutí.** Desktop používá klientskou knihovnu a [kontrakty v2](../../../Servers/TControlSvr.Net/TControl.Contracts/). SignalR přenáší dotazy, odpovědi a události. OpenIddict zajišťuje vydávání a ověřování tokenů. Wolverine směruje příkazy k lokálním handlerům. Databáze správy je oddělená od herní databáze.

**Důvod a ověření.** Uživatelské rozhraní může používat testovací relaci bez herních serverů. Hostitel soustřeďuje pravidla zápisu a audit. Při rozšiřování ověřte dostupnost funkcí na starším hostiteli. Vstupy do SQL předávejte jako parametry. [Testy přihlášení](../../../Servers/TControlSvr.Net/TControl.Host.Tests/SqlServerTests.cs) kontrolují typ parametru a chování instalované procedury při speciálních znacích.

## 4. Výpadek monitoringu má vlastní stav

**Rozhodnutí.** Provozní stav služby vychází z procesu, spojení, stáří odpovědi a známých problémů. Při přerušení přenosu z TControlu se zachová poslední výběr, aktuální počty se skryjí a zásahy se zablokují. Chybějící měření v grafu vytvoří mezeru.

**Důvod a ověření.** Správce musí odlišit nedostupný dohled od havárie služby. Zastavený proces s vypnutým restartem sám o sobě není výpadkem. Ověřte ztrátu a obnovení spojení, zprávu ze staré generace a skutečnou hodnotu nula hráčů. Viz [testy monitoringu](../tests/4OpenAdmin.Client.Tests/ServiceMonitoringTests.cs).

## 5. Zásah vyžaduje náhled, potvrzení a dohledatelný výsledek

**Rozhodnutí.** Před potvrzením ukázat konkrétní službu, skupinu a vedlejší účinky. Po ztrátě odpovědi dohledat výsledek podle původního ID operace. Automatické opakování řídicího příkazu je nepřípustné.

**Důvod a ověření.** Příkaz mohl proběhnout i bez doručené odpovědi. Při částečném výsledku je třeba vyhodnotit jednotlivé kroky. Oprava uložení restartu zachová stávající hodnotu, včetně vypnutého restartu. Pokud už někdo nastavení uložil, oprava nesmí hodnotu přepnout. Viz [testy klienta](../tests/4OpenAdmin.Avalonia.Tests/ServicePresentationTests.cs) a [serverových plánů](../../../Servers/TControlSvr.Net/TControl.Host.Tests/ServicePlanTests.cs).

## 6. Problém patří na přehled služeb

**Rozhodnutí.** Nejzávažnější aktuální problém a doporučený krok zůstávají viditelné i mimo filtr. Řádek ukazuje stručný důvod. Technické podrobnosti patří do detailu. Zvoneček eviduje události a přečtení, Operace uchovávají výsledky zásahů.

**Důvod a ověření.** Přečtením upozornění se závada neodstraní. Ověřte, že se správce dostane z hlášky na správný cíl bez odeslání příkazu a po návratu má zachovaný filtr. Počty výpadků a položek k řešení se mohou překrývat. Viz [testy hlášek](../tests/4OpenAdmin.Avalonia.Tests/ServiceAlertTests.cs).

## 7. Doporučení o závislostech jsou poradní

**Rozhodnutí.** V preview.9 slouží topologie k vysvětlení vazeb a dopadů. Doporučení sama nemění AutoStart, nevynucují údržbu a nespouštějí řetězec akcí. Stávající kontroly plánů zásahů zůstávají v platnosti.

**Důvod a ověření.** Spojení Mapy s TControlem nedokládá její registraci ve Worldu. Chybějící důkaz označte jako neověřený. Automatické řízení podle závislostí vyžaduje samostatné rozhodnutí a důkazy popsané v [plánu vývoje](ROADMAP.md).
