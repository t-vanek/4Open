# TControl a 4OpenAdmin 0.1.5

Revize zdrojů `Servers/TControlSvr.Net` v revizi `590d54df`. Závěry popisují tuto implementaci a izolované testovací prostředí na Linuxu s .NET 10. Konfiguraci běžící produkční instalace jsem neověřoval. Cesty níže jsou relativní vůči uvedenému adresáři.

## Jak spolu části systému komunikují

```text
4OpenAdmin každého operátora
              │  jedna obousměrná relace na operátora
              ▼
  TControl.Server  ─────► globální SQL databáze včetně TOPLogin
       │   │
       │   └────────────► místní procesy podle konfigurace
       ▼
  Login, World, Map, Relay a další nakonfigurované služby
```

1. Při startu načte Control konfiguraci a případně databázovou topologii. Pokud je globální databáze nakonfigurována a úvodní připojení selže, server ukončí start. Bez databáze může navazovat spojení se službami z konfigurace. Výchozí ověřování tehdy nepřihlásí žádného operátora.
2. Klient se připojuje k portu 3615, pokud správce nezvolil jiný port. Server ověří osobní účet přes `TOPLogin`, přidělí dočasné ID relace a vrátí roli, skupiny, stroje, typy služeb a globální příznak AutoStart. Klient si následně vyžádá seznam služeb.
3. Čtení i zápisy sdílejí přihlášení `CT_OPLOGIN_REQ`. Server posuzuje každý příkaz podle role. Stav služeb mohou číst všechny přihlášené role. AutoStart a ovládání služeb vyžadují All, Control, User nebo Service. Předverze jsou dostupné rolím All a Control. TControl umí více operací, než zatím zpřístupňuje 4OpenAdmin.
4. TControl sám navazuje odchozí spojení s herními službami. World a Map vyžadují konfiguraci PeerTls. Po ztrátě spojení se službou je výchozí interval dalšího pokusu 10 sekund. To je nezávislé na přihlášení administrátora.
5. Každou sekundu časovač zařadí kontrolu služeb, sběr lokálních metrik a kontrolu plánovaných událostí. Po 60 sekundách bez odezvy monitoru služby hlásí Control problém. Tento limit se nevztahuje na spojení administrátora. 4OpenAdmin.Console 0.1.5 kontroluje nečinnou relaci dotazem na služby standardně po 30 sekundách s výchozím časovým limitem požadavku 15 sekund.
6. Spouštět a zastavovat lze explicitně nakonfigurované místní procesy. Globální AutoStart je při startu načten z konfigurace a jeho síťová změna upravuje stav v paměti. Zvlášť se ukládá záměr restartu jednotlivých spravovaných procesů. Změna globálního příznaku sama o sobě nezaručuje stejnou hodnotu po restartu Control.

**Hlavní zdroje** jsou `TControl.Server/ControlWorker.cs:46–165`, `TControl.Server/Control/ControlService.cs:112–129,205–288`, `TControl.Server/Control/ControlService.Manager.cs:14–87,130–135,165–188`, `TControl.Server/Ops/IOperatorAuthenticator.cs` a `TControl.Server/ControlServerOptions.cs`.

## Doporučené pořadí úprav

| Priorita | Zjištění | Doporučená změna a ověření |
|---|---|---|
| 1 | Po úspěšném ověření duplicitního jména server zavře obě spojení. Staré přihlášení pouze pro čtení stále existuje a nemá stejnou kontrolu duplicit. | Zachovat původní relaci, odmítnout novou se samostatným výsledkem a používat jednotnou identitu dle databáze. V nasazení jen pro 4OpenAdmin vypnout starý vstup konfigurací. Ověřit dvě nezávislá spojení, různé účty, uvolnění účtu po odpojení i staré klienty. |
| 1 | Spojení administrátora používá nešifrované TCP a server naslouchá na všech IPv4 rozhraních. PeerTls pro herní servery tuto část nepokrývá. | Do zavedení TLS omezit přístup na důvěryhodnou privátní síť nebo zabezpečený tunel a odpovídající firewall. Doplnit volbu adresy naslouchání a ověřování certifikátu serveru. |
| 1 před nasazením správy procesů na Linuxu | Zastavení testovacího procesu selhalo při přesném ověření jeho identity. | Sjednotit zdroj stabilní identity procesu mezi správcem a službou. Zachovat ověření vlastníka a přesnou kontrolu identity. Zopakovat testy po restartu správce, odmítnutí cizí identity a korektního ukončení. |
| 2 | Ověřování účtu čeká na databázi v jediné frontě obsluhující i přihlášené klienty. Vstupní fronta a výstupní fronty nemají omezenou kapacitu. | Ověřovat s limitem času a souběhu mimo společnou frontu. Výsledek přijmout jen pro stále aktivní spojení a serializovat změny stavu. Omezit fronty, sledovat jejich obsazenost a chránit doručení odpovědí na příkazy. |
| 2 | AutoStart je oznámen všem operátorům stejnou zprávou. Zpráva nemá identifikátor operace. Seznam služeb neobsahuje samostatně hodnotu AutoStart. | Přidat verzované adresné potvrzení s ID požadavku, výsledkem a skutečnou hodnotou. Zachovat samostatnou událost pro ostatní klienty. Při ztrátě potvrzení neprovádět automatický zápis znovu. |
| 2 | Příkaz AutoStart přebírá hodnotu přes obecnou čtečku bez přísné kontroly formátu. | Před změnou stavu ověřit délku a přípustné hodnoty. Neplatný příkaz nesmí změnit stav ani vyvolat oznámení o změně. |

**Místa k úpravě** zahrnují `TControl.Server/Control/ControlService.Manager.cs:26–32,55–83,130–135,239–248`, `TControl.Server/Control/ControlState.cs:40`, `TControl.Server/Net/PacketServer.cs:30,59`, `TControl.Server/Net/PacketConnection.cs:23,43`, `TControl.Server/ControlWorker.cs:84,120–125`, `TControl.Protocol/PacketReader.cs:34–38`, `TControl.Server/Ops/LocalProcessController.cs:61,157,214–215` a `TControl.Server/Hosting/ManagedProcessLifetime.cs:26`.

## Ověření

V sestavení Release prošlo 16 testů protokolu a 82 testů serveru. Pět testů serveru selhalo. Jeden databázový test byl přeskočen bez nastavené testovací databáze.

| Třída | Selhávající test |
|---|---|
| ProcessAndMonitorTests | StartsConfiguredChild_RejectsDuplicate_AndFlushesOnGracefulStop |
| ProcessAndMonitorTests | DisposingController_DetachesAndReplacementRecoversSameChild |
| ProcessPersistenceTests | ManuallyStoppedService_RemainsStoppedAfterSupervisorRestart |
| ProcessPersistenceTests | AuthenticatedProbeDisconnect_DoesNotStopTheGame |
| ProcessPersistenceTests | SupervisorRestartDuringAcceptedStop_PreservesStopIntent |

V samostatném diagnostickém běhu vrátil `StopAsync` hodnotu false a zaznamenal `Process-control identity verification failed.` Ve čtyřech samostatných měřeních se hodnoty `Process.StartTime.ToUniversalTime().Ticks` téhož dítěte z pohledu rodiče a dítěte lišily o +27 588, +3 795, +826 a −1 038 ticků. Jde o pravděpodobnou příčinu na tomto stroji. Každé z pěti selhání nebylo individuálně trasováno.

Další tři dočasné scénáře nad testovacím ControlHarness s fiktivními účty potvrdily uzavření obou spojení při duplicitě, stejné oznámení AutoStart u dvou různých operátorů a zpoždění dotazu na stav po dobu simulovaného čekání na ověření druhého účtu. Tyto scénáře popisují současné chování. Nejsou součástí počtu úspěšných testů repozitáře.

Zdrojové soubory serveru, protokol, databáze ani produkční konfigurace nebyly změněny.
