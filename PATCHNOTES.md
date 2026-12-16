<h1 align="center">4Open</h1>

<p align="center">
  <strong>Přehled změn</strong><br>
  <strong>Čeština</strong> · <a href="PATCHNOTES.en.md">English</a>
</p>

<p align="center">
  <a href="README.md">Zpět na README</a> ·
  <a href="INSTALLATION.md">Instalační návod</a>
</p>

**25. října – 15. prosince 2026 · Klient do verze GRAFIKA 4.12 · Server .NET**

Klient pro Windows přešel výhradně na **64 bitů**. Volitelný grafický režim přináší dynamické stíny, odrazy na vodě a pohyb vegetace. Běžné teleporty už neopakují úvodní scénu. Na dvou testovaných trasách se samotné načtení cílové mapy zkrátilo z 625–1 125 ms na 93–110 ms.

[GRAFIKA 4.12](#grafika-412) · [GRAFIKA 4.8.2](#grafika-482) · [Pro hráče](#pro-hrace) · [Přidáno](#novinky) · [Opraveno](#opravy) · [Výkon](#mereni) · [Odebráno](#odebrane-funkce) · [Server a nástroje](#provoz) · [4OpenAdmin 0.6.3](#4openadmin-063) · [4OpenAdmin 0.6.2](#4openadmin-062) · [Omezení](#limity) · [Historie](#zmeny)

<a name="grafika-412"></a>

## GRAFIKA 4.12 · Postavy, výstroj a stíny

V moderním režimu DirectX 12 dopadá na blízké postavy venku jemné světlo od oblohy. Reaguje na natočení povrchu při animaci a se vzdáleností plynule slábne. Připojené části výstroje získaly široký odlesk. Zbroj, která je součástí modelu těla, používá stejné osvětlení jako postava.

Blízké stíny lépe zachovávají úzké detaily. V záhybech oděvu se zmírnilo ztmavení způsobené okolním zastíněním (SSAO). Rozlišení stínových map i počet vzorků zůstaly stejné.

### 4.11.1 · Oprava pádu při změně rozlišení

Klient dokončí snímek před změnou rozlišení a nové rozměry kamery a rozhraní použije až po úspěšném přepnutí. Zachová směr pohledu i přiblížení. Opravili jsme také chybu v DirectX 12, při které mohla prázdná pozice pro texturu stále odkazovat na dříve použitou texturu.

Ve hře prošla čtyři přepnutí mezi 3440 × 1440 a 1920 × 1080 s FXAA a SMAA. Ve verzi 4.12 zvládl samostatný test dalších 24 přepnutí na GPU a 24 na WARP bez validačních chyb. Při ztrátě grafického zařízení je stále nutný restart klienta.

### 4.11 · Vyhlazování a přechody detailů

V záložce **Grafika** můžeš vyhlazování vypnout nebo zvolit **FXAA** či **SMAA 1x**. Nízký profil ho nechává vypnuté, ostatní předvolby používají FXAA. Jména a rozhraní se vykreslují až po vyhlazení světa. Při pohybu kamery kolem hranice mezi dvěma úrovněmi detailů se modely méně často přepínají tam a zpět.

Na profilu Ultra s limitem 144 FPS jsme pro každou metodu a rozlišení měřili tři minutové průchody po stejné trase kamery. Tabulka uvádí medián časů GPU na 99. percentilu (P99). Nižší hodnota je lepší.

| Rozlišení | FXAA | SMAA 1x |
|---|---:|---:|
| 3440 × 1440 | 4,058 ms | 4,245 ms |
| 1920 × 1080 | 2,767 ms | 2,584 ms |

Při 3440 × 1440 přidalo SMAA na testovaném počítači 0,187 ms. Ve Full HD se výsledky mezi průchody překrývaly a dvě ze tří dvojic vyšly lépe pro FXAA. Z nižšího mediánu SMAA proto nelze vyvodit stálou výhodu.

### 4.10 · Stíny při otáčení kamery

Blízký stín stromu nebo jiného načteného statického objektu může zůstat na zemi i po otočení kamery mimo objekt. Opravili jsme také posun okrajů stínů a sjednotili stínování postav a připojených částí výstroje.

### 4.9 · Terén a voda

Terén se na slunci méně leskne. U opakujících se detailů povrchu se upravilo filtrování textur. Tam, kde ve vodě chybí odraz scény, se barva u obzoru řídí mlhou dané mapy.

### Bezpečnost klienta a dokumentace

- Z balíčku pro Windows jsme odstranili knihovnu DLL vydávající se za soubor `MON113.TAC`. Kontrola před nasazením ověřuje spustitelné soubory, importovaná data a všech 18 původních animací MON113 v archivu Gameforge.
- Klient už nespouští příkazy z `Event.loc`, nestahuje vzdálené obrázky plášťů a nepoužívá globální zachytávání kláves. Omezili jsme cíle webových odkazů a odstranili nepoužívané součásti pro identifikaci hardwaru a odesílání pošty.
- [Přehled projektu](README.md), [instalační návod](INSTALLATION.md) a poznámky k vydání jsou dostupné česky i anglicky. README upřesňuje komunitní cíl projektu.

<a name="grafika-482"></a>

## GRAFIKA 4.8.2 · Nastavení grafiky a rozhraní

Od verze 4.8 najdeš vedle záložek **Hra** a **Systém** také **Grafiku**. Verze 4.8.2 přidává **Rozhraní**. Kvůli běžným změnám už nemusíš ručně upravovat `config.ini`.

### Grafika

- **Zařízení a DirectX.** Vyber GPU nebo softwarové vykreslování na procesoru přes Microsoft WARP a DirectX 11 nebo 12. WARP je pomalejší a hodí se hlavně k diagnostice. Aktivní zařízení vidíš dole v okně.
- **Režim a kvalita.** Na DirectX 12 můžeš za běhu přepínat klasickou a moderní grafiku. DirectX 11 používá klasický režim. K dispozici jsou profily Nízký, Střední, Vysoký, Ultra a Vlastní. Přepnutí předvolby zachová vlastní hodnoty, expozici i limit FPS.
- **Efekty.** Samostatně nastavíš kvalitu a dosah dynamických stínů CSM, stínování SSAO, vodu, vítr v listí, FXAA, záři a expozici. Jednoduchý stín pod postavami má vlastní přepínač vedle FXAA.
- **Plynulost.** Vedle limitu FPS je nově VSync. Limit platí i v nabídkách. Vybrat můžeš některou z hodnot od 30 do 360 FPS nebo hraní bez limitu.

### Rozhraní

- **Jména příšer.** Seskupování stejných jmen můžeš vypnout nebo upravit jeho sílu a vzdálenost, od které se popisky slučují. Změny se projeví hned.
- **Písmo.** Náhled s českými znaky ukáže vybraný typ, velikost od 90 do 120 % a vyhlazování. Tlačítko **Výchozí písmo** vrátí do náhledu původní hodnoty. Volbu potvrď přes **Uložit písmo**.
- **Obnova rozložení.** **Obnovit chat** vrátí výchozí okna, karty a filtry chatu. **Obnovit panely** vrátí na původní místa lišty, ukazatele, minimapu, úkoly a inventáře. Každá akce má vlastní potvrzení a druhé rozložení zachová.

**Po restartu klienta** se projeví změny zařízení, verze DirectX, VSync a uloženého písma.

### Opravy a ověření

- Při změně profilu nebo režimu klient znovu využije vytvořené mapy stínů a textury odrazů. V testu se po této úpravě podařilo dvakrát zopakovat přechod z Vlastního na Nízký profil bez dřívější chyby DirectX 12.
- Opraveno ukončení klienta během načítání, vyhlazování textu a zalamování tlačítka pro přihlášení při větším písmu. Opakované načtení rozložení už nevytváří další kopie odpojených oken chatu.
- Na kopii konfigurace jsme ověřili uložení a načtení voleb po restartu, zrušení i potvrzení obou resetů a obnovu výchozího chatu ze tří samostatných oken.

### Měření ve hře

Na GPU s DirectX 12 při rozlišení 3 440 × 1 440 a limitu 144 FPS dosáhl klient v prvním souvislém úseku v popředí po vstupu do světa průměru **142,9 FPS**. Za 56,25 s vykreslil 8 036 snímků. U 99 % snímků nepřesáhl čas 8,09 ms. Dva snímky trvaly déle než 100 ms (114,4 a 129,1 ms). První snímek při vstupu trval 525,9 ms a do průměru se nezapočítal.

## GRAFIKA 4.7.6 · Plynulejší vykreslování

Klient seskupuje grafické průchody a před opětovným použitím obrazové paměti kontroluje, které příkazy už grafická karta dokončila. V měření verze 4.7.4 čekal procesor až 26krát během jediného snímku. Po úpravě ve verzi 4.7.5 a v kontrolním průchodu 4.7.6 stačilo nejvýše jedno čekání na snímek.

### Porovnání přímo ve hře

Test proběhl ve Windows x64 při rozlišení 3 440 × 1 440 s moderní grafikou a Direct3D 12. Po osmi sekundách zahřátí se osmkrát po 15 sekundách vystřídalo vykreslování bez limitu a s cílem 240 FPS. Tabulka zahrnuje šest celých úseků, kdy hra zůstala 90 sekund v popředí. Každý režim běžel 45 sekund.

| Režim | Snímků | Průměr FPS | P99 času snímku | Nejdelší snímek | Nejdelší čekání CPU na GPU |
|---|---:|---:|---:|---:|---:|
| Bez limitu | 23 600 | 524,4 | 4,13 ms | 12,52 ms | 0,473 ms |
| Cíl 240 FPS | 10 284 | 228,5 | 5,44 ms | 29,37 ms | 0,000 ms |

Během těchto 90 sekund nečekal procesor na GPU ani jednou déle než 16,67 ms. V nejdelším snímku se uplatnila mimo jiné příprava grafických bufferů. Počet objektů v záběru se mezi úseky lišil. Běžné spuštění zachovává dosavadní nastavení FPS.

Měřicí režim nově odděluje čas vykreslování na GPU, čekání procesoru a zobrazení snímku. Výpis uvádí i podíl snímků, kdy byla hra v popředí. [Návod k měření](Client/BUILD-CMAKE.md) popisuje volitelné porovnání tempa snímků.

<a name="pro-hrace"></a>

## Co se mění pro hráče

- **Spouštění hry.** Spouštěč pro Windows vyhledá `Game/x64/TClient.exe` a ověří, že jde o 64bitového klienta. Data a nastavení zůstávají ve složce `Game`.
- **Volba grafiky.** Klasické vykreslování zůstává dostupné. Moderní efekty jsou volitelné a vyžadují Windows x64 a Direct3D 12. Přihlašovací obrazovka, text a herní rozhraní zůstávají mimo obrazové efekty světa.
- **Postup hrou.** Nová postava začíná na 1. úrovni jako neutrální. Horní hranice je 140 úrovní pro hráče a 20 pro společníky.
- **Přihlašování.** U účtů se zapnutým dvoufázovým ověřením lze zadat šestimístný kód z e-mailu. Při platném návratu ze hry na výběr postavy není nutné znovu opisovat kód.

<a name="novinky"></a>

## Přidáno

### Grafika a prostředí

- Dvě kaskády dynamických slunečních stínů (CSM) s plynulým přechodem mezi blízkou a vzdálenou oblastí. Postavy a vegetace se účastní vykreslování stínů.
- Kontaktní stíny pod postavami a jemné ztmavení míst, kde se povrchy stýkají (SSAO).
- Výpočet osvětlení v lineárním barevném prostoru, záře jasných ploch (bloom), vyhlazování hran FXAA a převod vysokého rozsahu jasů do SDR. Monitor zůstává v režimu SDR.
- Odrazy a lom světla na vodě podle viditelné části scény. U okrajů obrazovky se odraz postupně vytrácí.
- Pohyb vybraných druhů vegetace ve větru, včetně jejich stínů. Venkovní mlha se mění se vzdáleností.

### Úkoly, svět a české rozhraní

- Doplněné mapy, objekty, herní tabulky, navigační data, české texty a slovníky pro další překlady.
- Náhled až devíti odměn u úkolu, doplněné dialogy NPC a regionální doručovací úkoly.
- V oblasti Gor se vrátilo šest událostních misí, **Trojstranný pakt**, úkol spojený s probuzením a úvodní výcvik. Dalších pět misí má funkční rekonstrukci.
- Obnovená registrace výcviku v Gripanu a doplněné počáteční dovednosti podle dostupných podkladů.
- Možnost nastavit uvítací poštu pro nově vytvořené postavy. Ve výchozím stavu je vypnutá a nevztahuje se zpětně na stávající postavy.

### Účet, společná hra a správa

- Volitelné ověření přihlášení e-mailem a možnost zopakovat zadání kódu v klientovi.
- Trvalé uložení bezpečnostního kódu účtu a blokace po opakovaných chybných pokusech. Odemčení platí pouze pro aktuální relaci.
- Pronájem soukromých místností, kontrola pozvánek a uvolnění místnosti při odchodu, vypršení pronájmu nebo restartu.
- Správa vlastních plášťů, registrace cechovních plášťů a výměna balíčků medailí.
- Cestování mezi kanály obsluhovanými mapovým serverem.

<a name="opravy"></a>

## Opraveno

### Vykreslování postav, výbavy a budov

- **Průsvitná kovárna a chybějící stěny.** Objekty scény opět správně zapisují hloubku. Stěny a střecha zakrývají interiér a po vykreslení se obnoví předchozí nastavení.
- **Problikávání povrchů a stínů.** Upraveno vzorkování stínových map a návaznost stínů na povrch. Na stojící postavě se při herní kontrole problikávání přestalo projevovat.
- **Vlasy, obrysy a výbava.** Jednotlivé části modelu používají vlastní správnou sadu transformací kostry. Pevné části výbavy přebírají osvětlení postavy. Úprava odlesků omezuje viditelné trojúhelníky na modelu.
- **Jízda.** Jezdce vykresluje jízdní zvíře v poloze sedla. Samostatný průchod už nemá kreslit tutéž postavu podruhé.
- **Vítr.** Výběr materiálů omezuje pohyb na ověřenou vegetaci. Při kontrole v táboře se listí pohybovalo a zdi i plot zůstaly pevné.
- **Voda a mlha.** Zmírněné pruhy na vzdálené hladině, deformace siluet u vody, tmavé plochy a přehnané obrysy. Vzdálené hřebeny a venkovní mlha se vykreslují odděleně od blízkých objektů.

### Teleporty a pohyb

- Běžné přesuny už nespouštějí dříve přehrané úvodní scény. Příslušné scény zůstaly zachované při opuštění tutoriálu a při platném přechodu mezi národy.
- Zamítnutá změna národa neovlivní další portál. Přesun společníka nebo přivolané bytosti nespotřebuje čekající scénu hráče.
- Po teleportu, změně kanálu nebo průchodu mírovou oblastí se zahodí neplatné hlášení o předchozím pádu.
- Pohybové dovednosti po úspěšném zásahu provedou návrat, teleport nebo nucený přesun podle pravidel cíle a mapy.
- Opraveny časovače přesunu společníků a cíle dvou portálů v oblasti Gor, které vedou na druhé strážní stanoviště a do úkrytu postavy Marka.

### Úkoly, výroba a navigace

- Opraveny odkazy na NPC, u kterých se úkoly přijímají a odevzdávají. V oblasti Gor prošlo kontrolou **244 definic** a oprava se dotkla **80 značek u 40 úkolů**.
- Tři mise v Tebekutu opět zadává i přijímá Houba. U úkolu Diannina přeměna je cílem odevzdání Karl.
- Výroba používá suroviny z inventáře. Úkolové předměty lze získat nezávisle na sortimentu obchodníka. Neznámé číslo úkolu už neumožňuje obejít platbu.
- Opraveny zastaralé volby v dialozích, obsluha vyskakovacích oken a kontrola příslušnosti NPC k mapě a národu.
- Upraveno umístění vybraných NPC a místo, kde se objevuje Marka. U Moraye se změnily bojové parametry pro výcvik, bez plošné změny poškození ve hře.

### Souboje, kořist a postup

- Opraveny požadavky na vlastnictví dovednosti, potřebnou výbavu, munici a aktivní efekty. Dovednost 201 opět kontroluje požadovaný efekt na cíli.
- Opraveno opotřebení výbavy při útoku i obraně, přenos výsledků vysávání života a odraženého poškození mezi servery.
- Opraveno přičítání zásluh za poškození nestvůry a rozlišení barev podle pozorujícího hráče.
- Jednotlivé sebrání předmětu i volba „Sebrat vše“ respektují stejná pravidla přístupu ke kořisti a rozdělení peněz ve skupině.
- Opraveny hranice zkušeností při přihlášení a opětovném připojení. Výpočet zkušeností a ukazatele duší ošetřuje chybějící údaje a číselné přetečení.
- Podle dostupných podkladů byly opraveny úrovně a životy nestvůr, sortiment obchodů, omezení předmětů podle národa a počáteční profily postav.
- 64bitový klient posílá u nákupu a obnovy cechovní dovednosti správný počet identifikátorů.

### Ukládání, pošta a inventář

- Server ukládá změny postav do trvalé fronty v SQL. Doplněna obnova stavu postav, rozpracovaných úkolů a obsazených území.
- Doručování herní pošty a odměn používá trvalé záznamy o zpracování. Při opakování požadavku lze rozpoznat již vydanou odměnu.
- Připravena databázová oprava předmětů, které starší server uložil mimo viditelné pozice kontejneru. Oprava zachovává předměty.
- Platby za pláště, změny vlastnictví a výměny medailí probíhají v jedné transakci.

<a name="mereni"></a>

## Výkon a načítání

- Kolizní data terénu se načítají jedním čtením souboru. V jednom z měřených úseků původní klient provedl **778 832 čtení**. Nový index umožňuje vyhledat buňku přímo v načtených datech.
- Navigace rozbalí až zvolenou trasu. V jedné oblasti tak při vstupu odpadá vytváření více než 310 tisíc jednotlivých tras. Připravená data se mezi vlákny předávají bez opětovného sestavování celé tabulky.
- Čtečka podporuje také osm starších souborů kolizí bez identifikátoru oblasti v záhlaví.
- Direct3D 12 opakovaně využívá paměť pro přenos textur a geometrie. Klient rychleji uvolňuje dokončené přenosy a při kopírování malého výřezu terénu zpracuje pouze potřebnou oblast.
- Klient znovu využívá výpočty společné pro objekty ve stejné kameře. Část textů a obrázků panelu postavy připravuje postupně po jednotlivých snímcích.

### GRAFIKA 4.7.3 · Měření načítání map

Windows x64, Direct3D 12, moderní grafika. Porovnání verzí 4.7.2 a 4.7.3 na stejném počítači. Hráč projel pět portálů. Dvě cílové oblasti se shodují s minulým měřením. Časy mapy jsou od uvolnění předchozí oblasti po dokončení načtení cíle.

| Co se měřilo | 4.7.2 | 4.7.3 |
|---|---:|---:|
| Načtení mapy u cíle X 2 851, Z 5 005 | 625 ms | 110, 94 a 93 ms |
| Načtení mapy u cíle X 1 541, Z 4 360 | 1 109 a 1 125 ms | 109 ms |
| První interval při vstupu do světa | 961,39 ms | 537,22 ms |
| Nejdelší snímek s přestavbou terénu mimo vstupy | 77,27 ms ze 44 snímků | 23,35 ms z 91 snímků |

Na třetí trase trvalo načtení mapy **78 ms**. Celý první interval po teleportu včetně dalších prací klienta trval 128–266 ms. Samotné načtení mapy tvoří jen část tohoto intervalu.

**Původní zásek 524 ms** pocházel z verze 4.7.1. V novém průchodu se po návratu do světa neopakoval. V původním snímku připadlo na přímo měřené kroky terénu 3,64 ms. Starý záznam neměřil zvlášť čekání na načítací vlákno, proto z něj nelze určit přesný podíl jednotlivých příčin.

- **V prvních 115 sekundách záznamu** před souběžným sestavováním klienta proběhlo 31 241 herních snímků mimo vstupy. Průměr byl 335,8 FPS a 99 % snímků trvalo nejvýše 6,75 ms.
- **Za celý test** proběhlo 97 508 snímků ve světě mimo vstupy. Průměr byl 335,3 FPS a 99 % snímků trvalo nejvýše 12,62 ms. Část testu ovlivnilo souběžné sestavení klienta.
- Záznam nehlásil chyby nahrávání textur ani vynechaná vykreslení. Nezaznamenal ani dvojí vykreslení hráče v hlavním barevném průchodu. Klient se ukončil s kódem 0.
- Po testu byla doplněna kompatibilita se staršími soubory kolizí. Samostatná kontrola porovnala všech 145 souborů TMH a 104 souborů PND, celkem 9 551 984 buněk a 4 702 801 tras. Finální sestavení prošlo kontrolou x64 a bylo nasazeno lokálně. Herní měření předcházelo této poslední úpravě.

<a name="odebrane-funkce"></a>

## Odebráno

- Podpora 32bitového klienta pro Windows, projekty Win32 a možnost spustit starý 32bitový program přes aktualizované spouštěče.
- Vykreslování přes Direct3D 9, jeho původní shadery, závislosti klienta na knihovnách D3D9 a D3DX9 a pokus SDL o načtení Direct3D 9 při zjišťování grafického adaptéru.
- Z herní složky zmizely starý spustitelný soubor `4Story.exe`, zastaralý zástupce a lokální 32bitové kopie `GdiPlus.dll` a `dbghelp.dll`.
- Ze staré procedury ukládání postavy byla odstraněna výjimka, která udělovala soukromý dárek podle jména postavy.

<a name="provoz"></a>

## Server, nástroje a provoz

- **Docker.** Lokální sestava zahrnuje služby Login, World, Map, Control a Patch, databázi SQL Server a Mailpit pro testovací poštu. Doplněny opakovaně použitelné certifikáty TLS, postup obnovy a dokumentace nasazování.
- **Správa služeb.** [4OpenAdmin](#4openadmin-052) se připojuje ke 4OpenOrchestratoru přes HTTPS. Konzole Happy v Rustu používá původní rozhraní Control přes TCP. Správa procesů podporuje řízené zastavení, obnovení po restartu a kontrolu oprávnění operátorů.
- **Přihlašování.** Mapový server ověřuje vlastnictví postavy. Interní řídicí spojení ověřují obě strany pomocí TLS. Aktualizována kryptografická závislost databázových projektů.
- **Síť a databáze.** Server odesílá zprávy po dávkách, omezuje fronty pomalých připojení a používá nové indexy pro přihlášení. Vzhled postav načítá hromadně. Změny doprovázejí migrace 023–061.
- **Sestavení a diagnostika.** Opraveno sestavení klienta v lokalizovaném prostředí Windows, načítání prostředků a ukládání adres v 64bitových výpisech pádů. Sestavení kontroluje architekturu i nepřítomnost závislostí na Direct3D 9.
- **Nastavení klienta.** Aktualizovány texty značky, místní připojení, volba vykreslování a rozložení chatu a inventáře. Úpravy zahrnují i širokoúhlé rozlišení 3 440 × 1 440.
- **Kontrola dat.** Přibyly nástroje pro porovnávání klientských souborů, export zvuků, překlady, evidenci původu obnovených dat a kontrolu rozdílů proti referenčnímu klientovi. Doplněno sledování importovaného balíku objektů ve Windows.
- **Měření.** Nástroje pro porovnání grafických režimů zaznamenávají časy snímků, nahrávání textur, přípravu rozhraní, vykreslování postav a nově také čekání na načítání objektů mapy.

## 4OpenAdmin · připravované změny

### Terminál instance

- `verify` rozlišuje provedení pokynu a připravenost služby. Chybějící registrace Mapy zůstane viditelná i po dokončení restartu. Tab a Shift+Tab procházejí návrhy, Ctrl+R vyhledá dřívější příkaz.
- Terminál nabízí 16 anglických příkazů. Vyzkoušejte `status`, `players`, `log --level warn` nebo `operations`. F1 zobrazí nápovědu, Tab doplní příkaz. Příkazy `start`, `stop` a `restart` nejprve zobrazí dopad. Plán schválíte přes `confirm <code>` nebo zrušíte přes `cancel`.
- Jedna konzole přes celou šířku ukazuje stav služeb i průběh zásahů. Z desktopu jsme odebrali nabídku Nástroje, navigaci, zvoneček, přehledy a formuláře správy. Odhlášení zůstává vedle názvu prostředí. Ve spodní liště vidíte počet hráčů a služeb k prověření. Registraci Mapy po restartu Worldu najdete pod oběma službami. Kliknutím na řádek otevřete podrobnosti a přes **Celý zásah** zobrazíte související události.
- Spodní lišta zobrazuje klávesové zkratky. F8 pozastaví nebo obnoví výpis, Ctrl+F otevře hledání a F1 dočasnou nápovědu. Esc zavře otevřený prvek nebo zruší náhled.
- Pomocí Ctrl+Shift+E otevřete kopírování a export filtrovaného výpisu do TXT nebo JSON. Vyčištění výpisu celé relace vyžaduje potvrzení.

<a name="4openadmin-063"></a>

### 4OpenAdmin 0.6.3 · Provozní konzole a ověření zásahu

- Po přihlášení se otevře [provozní konzole](Tools/4OpenAdmin/docs/DOMAINS.md). V levém ovládacím panelu vyberte službu. Přes **Spravovat** zkontrolujte a potvrďte zásah přímo z konzole. Průběh uvidíte pod živým výpisem. Konzole je v navigaci nad instancí. Kliknutím na název instance otevřete její přehled. Přes F12 nebo Alt+Home se vrátíte do konzole. Výpis můžete filtrovat, pozastavit a kopírovat.
- Po potvrzení příkazu můžete sledovat jednotlivé kroky, skrýt průběh a pokračovat v práci. Při delším čekání se výsledek aktualizuje v jedné položce zvonečku.
- Orchestrátor ověřuje stav procesu, odezvu služby a registrace Map ve Worldu. Chybějící registraci uvidíte přímo u příslušné Mapy. Historie uchová výsledek odděleně od provedení příkazu.
- Při [aktualizaci](Tools/4OpenAdmin/docs/REMOTE-CONTROL.md) použijte 4OpenAdmin a 4OpenOrchestrator 0.6.3. Po záloze databáze správy spusťte na zastaveném hostiteli `--init-db`. 4OpenAgent 0.6.1 zůstává kompatibilní.

<a name="4openadmin-062"></a>

### 4OpenAdmin 0.6.2 · Správa služby v jednom panelu

- Tlačítko **Spravovat** najdete na každé kartě služby. Pravý panel odděluje obnovu a údržbu od ručních zásahů. Před potvrzením ukáže cíl, dopady a zbývající čas.
- Přehled nabídne další krok podle stavu služby. Z Mapy čekající na World můžete přejít na příslušný herní svět. Po vypršení platnosti náhledu je nutné načíst nový.
- Mezi službami přepnete v levém seznamu nebo přes **Služby** v navigaci úzkého okna. [Klient 0.6.2](Tools/4OpenAdmin/docs/REMOTE-CONTROL.md) pracuje s Orchestrátorem a agentem 0.6.1 bez změny databáze.

<a name="4openadmin-061"></a>

### 4OpenAdmin 0.6.1 · Automatická obnova a údržba

- Správce může zvlášť pro každou službu zapnout automatické spuštění po výpadku a dočasně ho pozastavit během údržby. Ruční zastavení v 4OpenAdmin obnovu vypne.
- Mapa čeká na připravený World. Po opakovaných pádech se prodlužuje odstup mezi pokusy. V přehledu služby je vidět důvod čekání.
- Přechod z 0.6.0 vyžaduje `--init-db`. [Obnovu](Tools/4OpenAdmin/docs/REMOTE-CONTROL.md) je třeba povolit na instanci i pro roli správce.

<a name="4openadmin-060"></a>

### 4OpenAdmin 0.6.0 · Vzdálená správa služeb

- Přes 4OpenAgent můžete spustit, zastavit nebo restartovat existující kontejner Login, Patch, TLog, World nebo konkrétní Mapy. Náhled ukáže instanci, službu, závislosti a známý dopad na hráče či spojení.
- Historie zůstává oddělená podle účtu a instance. Po ztrátě odpovědi Orchestrátor dohledá výsledek v deníku agenta. Nejasný výsledek zablokuje další zásah až do ověření.
- Před aktualizací zálohujte databázi a deníky. Spusťte `--init-db`. [Řízení přes agenta](Tools/4OpenAdmin/docs/REMOTE-CONTROL.md) vyžaduje samostatné povolení na hostiteli, u agenta i pro roli správce.

<a name="4openadmin-056"></a>

### 4OpenAdmin 0.5.6

- Opravené rozbalovací nabídky zobrazují položky už při prvním otevření. Nástroje, záložky a ovládací prvky dostaly ikony a české nápovědy. U zásahů do služeb a oznámení nápověda rozlišuje náhled a potvrzení akce.
- [Jednotná navigace](Tools/4OpenAdmin/docs/DOMAINS.md) ukazuje v každém pohledu cestu od instance. `Alt+↑` otevře nadřazený pohled. Šipka zpět vrátí správce na konkrétní kanál, mapu, proces nebo do filtrovaného seznamu.
- Výběr služby otevře přímo její detail. Když služba zmizí nebo se změní její identita, správce musí znovu vybrat cíl.
- Instance zobrazuje souběžné problémy i po přečtení upozornění. Změna serveru už nemaže upozornění na neobsluhovaný kanál jiné skupiny.
- Procesy oddělují stav spojení a běh procesu. Dlaždice herních map ukazují číslo mapy i služby. 4OpenOrchestrator 0.5.5, 4OpenAgent 0.5.4 a databáze zůstávají beze změny.

<a name="4openadmin-055"></a>

### 4OpenAdmin a 4OpenOrchestrator 0.5.5

- [Přehled instance](Tools/4OpenAdmin/docs/DOMAINS.md) ukazuje hráče, herní servery a společné služby. Celkový počet hráčů se zobrazí jen při čerstvém hlášení každého viditelného Worldu.
- Ze serveru přejdete na kanál, mapu nebo službu. Šipky v horní liště vrátí předchozí výběr. Klávesy `Alt+Home` otevřou instanci.
- **Infrastruktura** ukazuje výkon, procesy služeb, úložiště a síť. Při ztrátě měření přestane zobrazovat živé hodnoty.
- Konzole V2 má příkazy `overview` a `infrastructure`. Příkaz `instance` zůstává dostupný. 4OpenAgent 0.5.4 ani databáze nevyžadují aktualizaci.

<a name="4openadmin-054"></a>

### 4OpenAdmin, 4OpenOrchestrator a 4OpenAgent 0.5.4

- V relaci s vybranou instancí se zobrazí povolené herní servery i bez oprávnění k zásahům. Změny přístupu ke skupinám se projeví i během relace.
- [Přehled infrastruktury](Tools/4OpenAdmin/docs/INFRASTRUCTURE.md) je dostupný přes `GetInstanceAsync()` a příkaz `instance` v konzoli V2. Zahrnuje verze, služby, dostupné prostředky, využití CPU, paměť, svazek dat a síť.
- Měření vyžaduje nového Agenta a Orchestrátor. Starší Agent dál hlásí stav služeb. Schéma databáze se nemění.

<a name="4openadmin-053"></a>

### 4OpenAdmin a 4OpenOrchestrator 0.5.3

- Po přihlášení se otevře [herní server](Tools/4OpenAdmin/docs/HERNI-SERVER.md) s grafem hráčů, obsazeností kanálů, přiřazením map a stavem služeb. Stávající správa zůstává přístupná přes nabídku Správa.
- Upozornění na nehlášený kanál otevře přímo jeho detail. Vyžaduje úplné aktuální hlášení mapových služeb z Worldu.
- Pro plný přehled aktualizujte také World, zapněte `Control:ReportMapChannels` a přiřaďte databáze konkrétní instanci. Schéma správy a agent 0.5.2 zůstávají kompatibilní.

<a name="4openadmin-052"></a>

### 4OpenAdmin, 4OpenOrchestrator a 4OpenAgent 0.5.2

- V přehledu služeb vybrané instance vidíte Login, Patch, TLog, World a každou Mapu. Stav kontejneru se zobrazuje odděleně od odpovědi CT. Stránka Instance ukáže také registraci Mapy a počet hráčů z čerstvého hlášení Worldu.
- Chyba čtení jednoho kontejneru ponechá tuto službu bez měření. Hostitel ověří identitu, adresy, revizi přiřazení a stáří dat. Aktualizace omezí podle oprávnění ke skupinám.
- Aktualizujte hostitele, observer, agenta a desktop. V observeru zapněte `CONTROL_OBSERVE_SERVICES=1` a [nastavte jména služeb a trasy CT](Tools/4OpenAdmin/docs/INSTANCES.md). Schéma databáze 0.5.1 se nemění. Ruční kontroly zůstávají pro Patch. Vzdálené změny procesů jsou vypnuté.

<a name="4openadmin-051"></a>

### 4OpenAdmin, 4OpenOrchestrator a 4OpenAgent 0.5.1

- [Instance](Tools/4OpenAdmin/docs/INSTANCES.md) má vlastní seznam služeb Login, Patch, TLog, World a Map. Orchestrator zachová jejich ID při restartu a přejmenování. Každá Mapa má vazbu na World ve své skupině.
- Na stránce **Instance** lze přepínat mezi službami a historií kontrol. Živý stav vzdáleného procesu je zatím dostupný pouze pro Patch. Ostatní služby mají označení **Pouze registrace**.
- Agent a hostitel 0.5.1 ověřují v hlášeních přiřazení instance, revizi a identitu služby. Před aktualizací zastavte hostitele, zálohujte databázi, konfiguraci a deníky a před spuštěním nové verze proveďte `--init-db`.

<a name="4openadmin-050"></a>

### 4OpenAdmin, 4OpenOrchestrator a 4OpenAgent 0.5.0

- Pole **Instance** se zobrazí nad uživatelským jménem, pokud profil obsahuje seznam instancí. Bez seznamu nabídne server povolené instance po ověření účtu ve stejném okně. Jedinou možnost klient otevře automaticky.
- Jeden účet může současně sledovat různé instance v samostatných oknech. Každé okno má vlastní relaci, přehled a historii kontrol. Po výpadku zůstává připojené ke stejnému cíli.
- [Režim více instancí](Tools/4OpenAdmin/docs/INSTANCES.md) podporuje dohled a jednorázovou kontrolu vzdáleného Patch. Původní nastavení bez seznamu agentů zůstává platné. Úplné schéma 0.4.3 nevyžaduje migraci.

<a name="4openadmin-043"></a>

### 4OpenAdmin, 4OpenOrchestrator a 4OpenAgent 0.4.3

- Místní příkaz `--rotate-agent OLD_SHA256 NEW_SHA256` ověří starý otisk a zachová vazbu na známý deník. Dokud kontrola čeká ve frontě nebo probíhá, hostitel výměnu odmítne. Pro nouzové odvolání zůstává `--revoke-agent`.
- Agent při novém připojení načte aktuální PFX. Když se obnoví přístup k původnímu deníku po chybě při startu, agent obnoví relaci bez ručního restartu.
- Při přechodu z 0.4.2 s agentem zálohujte databázi správy a před spuštěním proveďte `--init-db`. [Provozní návod](Servers/4OpenAgent/README.md) obsahuje postup výměny a opakovatelný test obnovy v Dockeru.

<a name="4openadmin-042"></a>

### 4OpenAdmin, 4OpenOrchestrator a 4OpenAgent 0.4.2

- V Avalonii otevřete **Uzly** z nabídky nebo detailu vzdáleného Patch. Uvidíte verzi agenta, spojení, proces, čas posledního hlášení a čitelnost deníku.
- **Ověřit Patch** uloží jednorázové měření. Historie obsahuje posledních 20 kontrol a umožňuje vyhledat starší výsledek podle ID. Po ztrátě odpovědi klient dohledává původní žádost.
- [Oprávnění](Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) oddělují čtení historie od vyžádání kontroly. Pilot zůstává omezený na jeden vzdálený Patch bez ovládání procesu. Schéma databáze 0.4.1 se nemění.

<a name="4openadmin-041"></a>

### 4OpenAdmin, 4OpenOrchestrator a 4OpenAgent 0.4.1

- Místní správce může příkazem `--probe-agent OPERATION_ID` jednorázově ověřit proces vzdáleného Patch. Příkaz `--agent-result OPERATION_ID` zobrazí původní výsledek.
- Agent zapisuje zahájení a výsledek do SQLite. Po ztrátě odpovědi se Orchestrator zeptá na výsledek původního kroku. Chybějící nebo nedokončený záznam zůstane neurčitý. Start, Stop a Restart na dálku jsou nadále vypnuté.
- U instalací s agentem po záloze spusťte `--init-db` a pro deník připravte trvalý adresář. [Návod pro 4OpenAgent](Servers/4OpenAgent/README.md) popisuje přechod, stavy a obnovu.

<a name="4openadmin-040"></a>

### 4OpenAdmin a 4OpenOrchestrator 0.4.0

- Potvrzený zásah rezervuje dotčené služby i pro AutoStart. Zastavení místního Worldu chrání spravované členy skupiny. Změny kontejnerů sdílejí jediný ovladač Dockeru.
- Přijatý plán a výsledky propojují ID jednotlivých kroků. Po výpadku zůstane zahájená operace bez potvrzeného výsledku ve stavu `Unknown`. Orchestrator ji neopakuje. Avalonia při konfliktu vysvětlí, kdy musí správce ověřit stav a uvolnit rezervaci.
- Před aktualizací nechte doběhnout frontu, zastavte hostitele, zálohujte databázi správy a spusťte `--init-db` i v místním režimu. [Postup aktualizace a obnovy](Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) popisuje kontrolu a uvolnění rezervací. API zůstává v2. Vzdálený Patch umožňuje pouze sledování.

<a name="4openadmin-033"></a>

### 4OpenAdmin a 4OpenOrchestrator 0.3.3

- Orchestrator připravuje náhled nad kopií stavu služeb. Při potvrzení a před spuštěním zásahu znovu ověří každý cíl a dopad na hráče nebo připojené klienty.
- Místní ovladač čte stav procesu a jeho identitu pod jedním zámkem. Zastavení místního Worldu dále zohledňuje spravované členy skupiny. Zastavení kontejneru World se týká jen daného kontejneru.
- Při aktualizaci nasaďte celý [balíček hostitele](Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) včetně nové knihovny `FourOpen.Orchestrator.Planning.dll`. Databáze, API v2 a protokol agenta zůstávají stejné.

<a name="4openadmin-032"></a>

### 4OpenAdmin a 4OpenOrchestrator 0.3.2

- Orchestrator dál sbírá stav služeb i při čekání na databázi nebo při pomalém připojení správce. Před odesláním každého snímku znovu ověří přístup.
- Pokud chybí změna služby nebo nastavení, desktop si vyžádá celý přehled. Přeskočená měření sama o sobě obnovu nevyvolají.
- Desktop ověřuje, které zásahy služba podporuje. Při změně během potvrzování zastaví neplatnou akci. Stav vzdáleného Patch přiřadí podle identity uzlu.
- Přechod z 0.3.1 zachovává databázi i profily. [Dokumentace](Tools/4OpenAdmin/docs/README.md) popisuje aktualizaci a nové diagnostické údaje.

<a name="4openadmin-031"></a>

### 4OpenAdmin a 4OpenOrchestrator 0.3.1

- [4OpenAgent](Servers/4OpenAgent/README.md) umožňuje sledovat jeden vzdálený Patch. Připojuje se k Orchestratoru přes vzájemně ověřené TLS. Pilot je ve výchozím nastavení vypnutý a nepovoluje zásahy.
- V přehledu služeb rozlišíte výpadek agenta, nedostupné měření procesu a chybějící odpověď Patch. Uzel najdete podle názvu.
- Diagnostika měří dobu požadavku včetně auditu a čekání ve frontách. Při chybě doplňkového auditu zůstává potvrzení uloženého zásahu dostupné.

<a name="4openadmin-030"></a>

### 4OpenAdmin a 4OpenOrchestrator 0.3.0

- TControl se přejmenoval na **4OpenOrchestrator**. V přehledu služeb, diagnostice a oznámeních jej najdete pod názvem Orchestrator.
- [Aktualizujte hostitele](Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) a případné vlastní spouštěcí příkazy na `FourOpen.Orchestrator.Host.dll`. Klienty v .NET znovu sestavte s odkazy na `FourOpen.Orchestrator.*`.
- Přechod z preview.13 zachovává profily, certifikáty, klíče MFA, schéma databáze i síťové protokoly. Použijte původní konfiguraci a adresáře stavu.

<a name="4openadmin-024"></a>

### 4OpenAdmin 0.2.4 a TControl preview.13 · Globální služby

- V profilu Dockeru 4open lze spustit, zastavit a restartovat Login, Patch a TLog. Přehled odděluje globální služby od Worldu a Map jednotlivých skupin. TControl ukazuje svou verzi a čas startu.
- Login a Patch ukazují počet klientských spojení. Připojení prvního klienta nebo ztráta známého počtu vyžaduje před zastavením a restartem nový náhled.
- Nový TLog přijímá provozní zprávy přes UDP a hlásí počty přijatých a odmítnutých zpráv. Původní archiv SQL zůstává samostatný.
- U převzatých procesů v Linuxu se správně uloží zastavený stav i při nedostupném návratovém kódu.
- Pro přechod z 0.2.3 znovu spusťte konfiguraci s přepínačem -Admin a sestavte také control-helper. Skupina 0 řídí oprávnění ke společným službám. [Postup aktualizace](Tools/4OpenAdmin/docs/README.md)

<a name="4openadmin-023"></a>

### 4OpenAdmin 0.2.3 a TControl preview.12 · Registrace Map ve Worldu

- V záložce **Závislosti** u Worldu uvidíte každou Mapu, počet hlavních postav a čas měření. Detail Mapy ukáže její registraci ve stejné skupině.
- Pokud World neeviduje běžící Mapu s ověřenou odezvou, přehled služeb a zvoneček nabídnou kontrolu registrace. Při více Worldech zadejte vazbu v pravidlech TControlu.
- Nula hráčů, chybějící registrace a neověřený stav se zobrazují odděleně. Ztráta dat neuzavře incident.
- Pro jednotlivé registrace aktualizujte TWorld.Server a TControl.Host. Starší sestavy dál poskytují souhrny. Změny nevyžadují migraci databáze ani aktualizaci Mapy.

<a name="4openadmin-022"></a>

### 4OpenAdmin 0.2.2 a TControl preview.11 · Spolehlivost správy služeb

- Při souběhu výpadku a chyby uložení restartu uvidíte nejdřív výpadek. Detail služby ukazuje i další problémy. „K řešení“ počítá každou službu jednou. Ve zvonečku můžete jednotlivá upozornění otevřít a sledovat jejich vyřešení.
- Při zastavení a restartu se počet hráčů aktualizuje přímo v náhledu. Když se na prázdnou službu připojí hráči nebo přestane být dostupný známý počet, zvolte „Obnovit náhled“. Zásah pak potvrďte samostatně. Stejné pravidlo kontroluje TControl před provedením.
- Při nesouladu počtů mezi Worldem a Mapami otevře „Porovnat počty“ měření jednotlivých služeb včetně času.
- Po výpadku se otevřený seznam operátorů obnoví automaticky. Až do nového načtení jsou změny blokované. Výsledky hledání předmětů z předchozího spojení zůstanou označené až do nového hledání.

Pro úplnou kontrolu zásahů aktualizujte nejdříve TControl.Host na preview.11. Přechod z preview.10 nevyžaduje migraci databáze.

### 4OpenAdmin 0.2.1 · Přihlašovací formulář

Přepínač světlého a tmavého vzhledu je uprostřed nad formulářem. Úvodní pokyn nyní zní „Zadejte své uživatelské jméno a heslo.“

### 4OpenAdmin 0.2.0 · Přihlášení a obnova přístupu

Přihlášení a obnova účtu mají společné rozložení se světlým i tmavým vzhledem, původním logem 4Open a ukazatelem dostupnosti serveru. Při obnově hesla vidíte, ve kterém kroku jste. Pokud nemáte přístup k ověřovací aplikaci, můžete přejít z výzvy k zadání kódu přímo na obnovu přístupu.

### 4OpenAdmin 0.1.20 a TControl preview.10 · Zabezpečení operátorů

Přihlašovací okno nově nabízí obnovu hesla a přístupu ke druhému faktoru. V modulu Bezpečnost můžete ověřit e-mail, nastavit TOTP a získat deset záložních kódů. Správci mohou sledovat relace, odvolat přístup, vyřizovat žádosti o pomoc a měnit pravidla dočasných blokací. [Nastavení a obnova](Tools/4OpenAdmin/docs/README.md#přístup-operátorů-od-0120).

Po restartu Worldu Mapa znovu zaregistruje připojené postavy. Po restartu Mapy se aktualizovaný TClient pokusí hráče automaticky vrátit do hry pomocí jednorázového tokenu. Pokud se počty hráčů ve Worldu a na Mapách déle rozcházejí, 4OpenAdmin na rozdíl upozorní.

V detailu služeb World a Mapa v místním Dockeru můžete spustit, zastavit nebo restartovat vybraný kontejner. Před potvrzením uvidíte cíl a dopad na hráče. Výsledek najdete v Operacích. Když nelze ověřit stav kontejneru, aplikace zásahy zablokuje.

Na kartě Diagnostika najdete graf odezvy za poslední půlhodinu, historii výpadků, stav obnovy tokenu a export do JSON. Klient kontroluje spojení po návratu z nečinnosti a po změně sítě. Čekání na další pokus lze přeskočit tlačítkem Připojit ihned.

Po výpadku spojení s TControlem se 4OpenAdmin automaticky připojuje na pozadí. Dokud nedostane čerstvá data, zobrazuje poslední známý stav a blokuje zásahy. Odeslané příkazy neopakuje. Pokud přihlášení ztratí platnost, je třeba se přihlásit znovu.

Vyhledávání podle ID funguje i v katalogu s bezejmennými předměty. Pokud takovou položku vyhledáte přímo, desktop zobrazí „Bez názvu“. Na kartě Závislosti přibyl počet registrovaných spojení Worldu s časem měření. Ověření konkrétní Mapy stále vyžaduje protokol Worldu.

Při výpadku monitoringu zůstává v seznamu poslední výběr i při hledání podle textu hlášky. Po obnovení spojení se filtr přepočítá z nových dat. S aktualizovaným TControlem desktop nabízí zásahy jen v povolených skupinách. Ostatní skupiny lze dál sledovat.

V seznamu služeb otevře Enter detail a přesune fokus na tlačítko zavření. Escape vrátí fokus na stejnou službu i po změně řazení. [Místní Docker pro 4OpenAdmin](Tools/4OpenAdmin/docs/README.md#místní-docker-pro-4openadmin-ve-windows) spustí TControl.Host s HTTPS a zobrazí jen nakonfigurovaný World a Mapu.

<a name="4openadmin-0110"></a>

### 4OpenAdmin 0.1.10 · Přehled služeb

[Průvodce vývojem 4OpenAdmin](Tools/4OpenAdmin/docs/README.md) · [Ukázky rozhraní](Tools/4OpenAdmin/src/4OpenAdmin.Avalonia/STYLE.md#kontrola-vzhledu)

- Kliknutím na počty nad seznamem zobrazíte všechny služby, služby v provozu, výpadky nebo problémy k řešení. Při ztrátě spojení s TControlem se aktuální počty skryjí.
- V řádku vidíte jeden provozní stav a stručný důvod potíží. Upozornění nad seznamem nabídne další krok i u služby mimo filtr. Oprava již uloženého nastavení nemůže přepnout automatický restart.
- Topologie ukazuje vazby vybrané služby i dopad na ostatní služby. Šipkami lze procházet služby a delší seznamy vazeb. Otevření karty nic nespouští.
- Detail odděluje přehled, výkon, závislosti a historii. Ta zachová až 30 pozorovaných změn v aktuální relaci. Evidenci zásahů dál najdete v Operacích.

<a name="4openadmin-019"></a>

### 4OpenAdmin 0.1.9 a TControl preview.9 · Závislosti služeb

- Přehled služeb ukazuje problém a další krok přímo u služby. Nejdůležitější problém zůstane nahoře i při filtrování. Po potvrzení uvidíte průběh a výsledek zásahu bez přepnutí do historie.
- V přehledu **Topologie** lze projít vazby a zjistit, proč by služba čekala nebo které další služby by ovlivnila odstávka. Podmínky běží v simulaci. AutoStart i potvrzované zásahy fungují dosavadním způsobem.
- TControl kontroluje pořadí startu, cykly, konflikty, zdraví závislostí a nastavení restartu Worldu. Registraci Map ve Worldu zatím nelze potvrdit. Ze stávajícího preview.8 není potřeba měnit databázi.
- Karta **Výkon** ukazuje hráče, relace a odezvu za posledních 5, 15 nebo 60 minut v rámci přihlášení. Výpadky jsou vidět jako mezery. Služby lze seskupit i podle hostitele.

<a name="4openadmin-018"></a>

### 4OpenAdmin 0.1.8 · Upozornění

- Zvoneček ukazuje počet nepřečtených zpráv. Záložka Aktivní ponechá problém viditelný i po přečtení. Z upozornění lze otevřít detail služby nebo vlastního zásahu.
- Při výpadku monitoringu vznikne jediné společné upozornění. Obnovení služby potvrdí dvě různé odpovědi. Otevření historie nevytváří další hlášení.
- Panel v paměti uchovává aktivní problémy a posledních 100 uzavřených položek do odhlášení. Události mezi snímky nebo mimo relaci může vynechat. TControl zůstává ve verzi preview.8.

<a name="4openadmin-017"></a>

### 4OpenAdmin 0.1.7 · Rozhraní Avalonie

- Služby lze řadit podle sloupců a seskupovat podle skupiny, typu nebo stavu. Vedle seznamu je detail s posledním měřením. V úzkém okně se seznam a detail střídají.
- Potvrzení zásahu rozlišuje dopad na proces a automatický restart každé služby. Historie odděluje výsledek od aktuálního stavu. V auditu lze rozbalit původní kódy a ID.
- Předměty a Oznámení mají vlastní výběr skupiny. U oznámení se před náhledem zobrazí nepodporované znaky.

<a name="4openadmin-016"></a>

### 4OpenAdmin 0.1.6 · TControl.Host 2.0.0-preview.8

- **Moje zásahy.** Operátor dohledá své příkazy z jiného počítače i přes službu, která byla členem skupiny při zastavení Worldu. Detail rozlišuje potvrzený plán, provedené kroky, uložení restartu a současný stav. Případná oprava vyžaduje nový náhled a potvrzení.
- **Obnova spojení.** Klient po ztrátě odpovědi ověřuje výsledek podle uloženého ID. Příkaz neopakuje. Místní neověřený výsledek odlišuje od nejistého výsledku na serveru.
- **Audit.** S oprávněním `audit.read` lze hledat podle období, operátora, operace, akce a výsledku. Záznam `Handled` potvrzuje zpracování volání. Průběh zásahu se eviduje samostatně. Konzole přidává `history`, `audit-search` a `more`.

**Přechod z preview.7.** Po dokončení fronty zastavte hostitele, zazálohujte databázi správy, stav procesů a klíče a spusťte `dotnet TControl.Host.dll --init-db`. Migrace doplní vazby ze starších plánů a indexy auditu. Herní databáze se nemění. [Pokyny pro správce](Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md)

<a name="4openadmin-015"></a>

### 4OpenAdmin 0.1.5 · TControl.Host 2.0.0-preview.7

[Desktopová aplikace 4OpenAdmin](Tools/4OpenAdmin/DISCOVERY.md) najde server podle důvěryhodného profilu. Operátor se přihlásí přímo v Avalonii, včetně ověření druhým faktorem, pokud je zapnutý. V jedné osobní relaci může sledovat služby i provádět změny podle svých oprávnění.

- **Živý přehled.** Služby lze filtrovat podle skupiny, typu nebo stavu. Přehled zvlášť ukazuje, zda proces běží, spojení je otevřené a služba odpovídá. Když TControl přestane dodávat aktuální data, aplikace ponechá poslední snímek na obrazovce a zablokuje změny.
- **Ovládání služeb.** Operátor může spustit nebo zastavit proces, obnovit spojení, změnit automatický restart služby nebo přepnout AutoStart celého prostředí. Náhled vypíše dotčené služby a platí 30 sekund. TControl před provedením znovu ověří cíl. Po obnově spojení aplikace čeká na první odpověď z nového spojení.
- **Historie operací.** Při ztrátě odpovědi aplikace dohledá výsledek podle původního ID i po novém přihlášení. Příkaz automaticky neopakuje. U výsledku `Partial` ukáže, která nastavení restartu se nepodařilo uložit. Operátor může zopakovat jen tyto zápisy.

**Zastavení Worldu vypne automatické restarty všech spravovaných služeb v jeho skupině.** Ostatní procesy mohou běžet dál. Po opětovném spuštění se automatický restart povolí jen u Worldu. U ostatních služeb ho podle potřeby povolte jednotlivě.

**Přechod z preview.6.** Nechte doběhnout frontu, zastavte původní službu TControl.Host a zálohujte databázi správy, stav procesů a klíče. S novou verzí hostitele a původním připojením k databázi správy spusťte `dotnet TControl.Host.dll --init-db`. Příkaz doplní tabulku `ServiceActionReports` do SQLite nebo SQL Serveru. Herní databáze se nemění. Podle [návodu k aktualizaci hostitele](Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) ověřte server a potom aktualizujte desktop a konzoli. Klientská knihovna i konzole mají verzi 0.2.0-preview.7. S preview.6 nový desktop umožňuje služby pouze sledovat.

**Ověření.** Na Linuxu prošlo 266 testů včetně zkoušek se SQLite a SQL Serverem. Zbývá ověřit běh na Windows a načtení skutečné herní topologie z `TGlobal_gsp`.

<a name="limity"></a>

## Známá omezení

- Při přepínání oken mohou ve verzi 4.7.6 přetrvávat krátké záseky. V prvním a posledním úseku dvouminutového porovnání jsme po změnách aktivního okna naměřili tři čekání nad 16,67 ms, nejdéle 39,02 ms. Při dalším přepínání po skončení porovnání dosáhlo jedno čekání 71,73 ms.
- Průchod ve verzi 4.7.3 nezahrnoval jízdu. Diagnostika zaznamenala i modely bez platné animace nebo vazby na kostru. Počítadlo zahrnuje také objekty prostředí a samo neurčuje, zda byla na obrazovce vidět chyba.
- Odrazy vody využívají obraz dostupný v záběru. Mimo záběr se do výpočtu stínů přidávají jen načtené statické objekty a pouze v blízké stínové mapě.
- Část obsahu Goru, včetně vybraných misí a obrany Moraye, je rekonstruovaná. Úplná shoda s referenční verzí a všechny průchody po restartu serveru zůstávají neověřené.

<a name="zmeny"></a>

## Historie změn

| Období | Hlavní oblast | Commity |
|---|---|---|
| 25. 10. | Herní služby, přístup k účtu, sestavení, Happy a Docker | `683e693` `b7c7fe4` `615043f` `f2f16c7` `5df304a` `6d4b4ef` `a240057` |
| 28. 10. | Referenční data, nástroje a obnovený obsah | `c68249f` `308c693` `2e68277` |
| 28. 10. | Postavy, úkoly, pohyb, české rozhraní a nastavení obrazu | `61006ef` `84018c5` `070673a` `706a8ad` `19feb56` `e2c69c2` |
| 28. 10. | Pravidla hry, kanály, dovednost 201 a ověření nasazení | `949d26c` `7ec3c81` `4eb9a14` |
| 2.–3. 11. | Ukládání, pošta, Gor, klientská data a obnova serveru | `9f57407` `f469317` `2f4783c` `fa7ef82` `5bac62a` |
| 13. 12. | SDL3 a bgfx, grafika 4.6 až 4.7.2, přechod na x64 a teleporty | `80e32ed` `4139660` |
| 13. 12. | GRAFIKA 4.7.3, načítání mapy a navigace | `00a7c92` |
| 13. 12. | GRAFIKA 4.7.4 až 4.7.6, synchronizace GPU a měření tempa snímků | `e60d7de` |
| 13. 12. | GRAFIKA 4.8 až 4.8.2, grafické profily a nastavení rozhraní | `1106335` |
| 13. 12. | České a anglické návody, přehled změn 4.8.2 a komunitní cíl | `e319855` `f8e4633` |
| 14. 12. | Odstranění rizikových součástí klienta a kontrola balíčku pro Windows | `8fa6819` |
| 14. 12. | GRAFIKA 4.9 až 4.12, terén, voda, stíny, SMAA, změna rozlišení a osvětlení postav | `fc78981` |
| 15. 12. | 4OpenAdmin 0.1.3–0.1.5 a TControl v2 preview.5–preview.7, přihlášení, stav migrace, monitoring a ovládání služeb | `4bb3f13` `f9dc81b` `9b27db6` |

Podklady k ověření zahrnují [audit klienta x64](Client/X64-AUDIT.md), [postup měření grafiky](Client/BUILD-CMAKE.md), [audit úkolů Goru](Gameforge/gor-full-audit.json), [stav obnovy herního obsahu](Gameforge/baseline-readiness.json) a [návod k nasazení](INSTALLATION.md).
