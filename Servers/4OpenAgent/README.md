# 4OpenAgent · 0.6.1

## Automatická obnova

Orchestrátor může po potvrzení pravidla vyžádat spuštění ověřeného zastaveného procesu. Agent používá stejný protokol, oprávnění socketu a trvalý deník jako pro ruční Start. Další síťové porty ani přístupy do databáze nepotřebuje. [Nasazení a údržba](../../Tools/4OpenAdmin/docs/REMOTE-CONTROL.md).

## Volitelné ovládání služeb

Základní `compose.yaml` slouží k dohledu. [Návod pro vzdálenou správu](../../Tools/4OpenAdmin/docs/REMOTE-CONTROL.md) popisuje přechod na 0.6.0, oprávnění a obnovu při výpadku. Volitelný [doplněk Compose](compose.control.yaml) přidává samostatný místní proces pro Start, Stop a Restart. Zachovejte původní deník. Agent před změnou ověřuje přiřazení služby, stav a identitu kontejneru.

## Přechod z 0.5.2

Po aktualizaci Orchestrátoru na 0.5.4 aktualizujte agenta. [Měření infrastruktury](../../Tools/4OpenAdmin/docs/INFRASTRUCTURE.md) lze vypnout nastavením `Agent__ReportInfrastructure=false` v prostředí procesu. Observer se nemění.

## Přechod z 0.5.1 na 0.5.2

Zálohujte konfiguraci, databázi, certifikáty a deník. Nasaďte Orchestrator, observer, agenta a 4OpenAdmin 0.5.2. Schéma úplné instalace 0.5.1 se nemění. Pro více služeb zapněte `CONTROL_OBSERVE_SERVICES=1` v observeru. Přiložený Compose ponechává i `CONTROL_OBSERVE_PATCH_ONLY=1`, aby při postupné aktualizaci starší pomocná služba zůstala v režimu čtení. Samostatně nastavený starší příznak zpřístupní pouze Patch.

Na jednom stroji agent sleduje kontejnery jednoho projektu Compose. Při výchozím projektu `4open` použijte tato jména.

| Služba | Skupina | Číslo | Compose service | Kontejner |
|---|---:|---:|---|---|
| Login | 0 | 1 | loginsvr | 4open-loginsvr |
| Patch | 0 | 1 | patchsvr | 4open-patchsvr |
| TLog | 0 | 1 | logsvr | 4open-logsvr |
| World | 1 | 1 | worldsvr | 4open-worldsvr |
| Map | 1 | 1 | mapsvr | 4open-mapsvr |
| Map | 1 | 2 | mapsvr-1-2 | 4open-mapsvr-1-2 |
| World | 2 | 1 | worldsvr-2-1 | 4open-worldsvr-2-1 |

Pro jiné kombinace připojte ke jménu služby `-skupina-číslo`. Nastavte i `container_name` na `<projekt>-<služba>`. Observer ověřuje jméno a štítky Compose včetně čísla repliky ve jménu služby. Stav `running` znamená běžící kontejner. Přístup k API Dockeru mají jen izolované pomocné služby. Agent nepotřebuje Docker socket. Jeho hlášení neobsahují přihlašovací údaje k herním službám.

Při spojení se starší stranou je dostupný jen Patch. Ostatní stavy se nedopočítávají z Patch. [Nastavení tras CT a ověření výsledků](../../Tools/4OpenAdmin/docs/INSTANCES.md) popisuje rozdíl mezi procesem, odezvou služby a registrací Mapy.

## Starší instalace

Při přechodu z 0.5.0 nejprve zastavte hostitele, zálohujte databázi, konfiguraci i deníky a na hostiteli spusťte `--init-db`. Zachovejte `NodeId`, číslo trasy Patch a klientský certifikát. Seznam služeb spravuje Orchestrator. Agent 0.5.1 si při navázání spojení ověřuje přidělenou instanci a prostředí. V hlášení potvrzuje také revizi seznamu a ID sledovaného Patch. Změna registrace ukončí starou relaci. Při spojení s verzí 0.5.0 zůstává původní režim bez tohoto potvrzení.

Pro více agentů u jednoho Orchestratoru začněte [nastavením instancí](../../Tools/4OpenAdmin/docs/INSTANCES.md). Každý agent potřebuje vlastní certifikát a trvalý deník. V tomto režimu před příkazy správy agenta na hostiteli vkládejte `--agent-node GUID`. Následující příklad popisuje původní konfiguraci s jedním agentem.

Následující základní příklad používá jeden vzdálený linuxový server s kontejnerem Patch (ID 1281). Na žádost správce může jednorázově ověřit stav Patch a uložit výsledek do místního deníku. Start, Stop a Restart zůstávají vypnuté. Orchestrator dál ověřuje odpovědi služby vlastní cestou přes CT. Desktop může být vypnutý. Běžný lokální profil 4Open nevyžaduje změny a agent je ve výchozím stavu vypnutý.

| Spojení | Kdo smí co dělat |
|---|---|
| 4OpenAdmin → Orchestrator na 7443, `/admin/v2` | Osobní přihlášení správce, stávající oprávnění a MFA. |
| 4OpenAgent → Orchestrator na 7444, `/agents/v1` | Přímý WebSocket přes TLS s klientským certifikátem. `Open` a `Report`. Na stejném spojení může hostitel požádat o `ObservePatch` nebo `ReadStep`. |
| Orchestrator → Patch na 3717 | Stávající monitorovací spojení CT s vlastním mTLS a rolí Control. |
| 4OpenAgent → lokální pomocná služba | `GET /patchsvr` a `GET /observe/{číselná adresa}` přes unixový socket `/run/4open-observer/patch.sock`. |

Všechny tři síťové cesty veďte přes privátní síť nebo VPN. Na firewallu povolte port 7444 jen z adresy uzlu a 3717 jen z Orchestratoru. Agent žádný port neotevírá. Pro přístup vzdáleného desktopu samostatně nastavte vazbu 7443, DNS, certifikát, `Identity:Issuer` a profil [Discovery](../../Tools/4OpenAdmin/DISCOVERY.md). Výchozí profil používá localhost.

## 1. Připravte oddělené testovací prostředí

- Zálohujte databázi správy a konfiguraci. Ukončete rozpracované zásahy. Zvolte samostatný náhodný GUID uzlu, název a prostředí. Příklady níže nahraďte vlastními hodnotami.
- Na uzlu vytvořte klíč a žádost o klientský certifikát s EKU Client Authentication. Použijte vyhrazenou vývojovou CA, která podepisuje přímo koncové certifikáty. Soukromý klíč CA uchovejte mimo uzel. Privátní klíč uzlu zůstane na uzlu.
- Pro port 7444 připravte serverový PFX s EKU Server Authentication a DNS jménem v SAN. Zajistěte správný čas. Pilot s vlastní CA nestahuje CRL ani OCSP. Používejte krátce platné certifikáty, oddělené CA a lokální odvolání. Při výměně certifikátu serveru nebo CA restartujte příslušnou službu.
- Ověřte SHA-256 veřejného certifikátu agenta nezávislou cestou. Příkaz `openssl x509 -in agent.pem -outform DER | openssl dgst -sha256` vrátí otisk. Pro schválení použijte jen 64 hexadecimálních znaků bez oddělovačů.

## 2. Nastavte 4OpenOrchestrator

Postup platí pro [FourOpen.Orchestrator.Host](../4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) nasazený přímo na počítači s adresou VPN. V kontejneru by adresa musela patřit jeho síťovému rozhraní. Nepoužívejte veřejnou vazbu ani zástupnou adresu.

Do stávajícího `Control:Servers` vložte nebo v něm nahraďte jedinou položku Patch. Ostatní položky ponechte. Nastavte `Control:ConfiguredServersOnly` na `true`. Odeberte místní definici procesu a případnou lokální kopii Patch z profilu. Na Patch nastavte odpovídající `Monitoring:Tls`, povolený certifikát Control, typ 5 a port 3717. Pro CT použijte samostatné certifikáty.

```json
{
  "Group": 0, "Type": 5, "ServerId": 1, "Name": "TPATCH_GSP",
  "Host": "patch01.lab.example", "Port": 3717, "MonitorChannel": true,
  "PeerTls": {
    "CertificatePath": "/etc/4open/ct-control.pfx",
    "ServerName": "patch01.lab.example",
    "ServerSha256": "<otisk certifikátu CT služby Patch>"
  }
}
```

Nastavení pro server i příkazy správy načtěte ve stejném pracovním adresáři se stejnou databází a identitou. Případná hesla PFX (`Agents:ServerPassword`, `PeerTls:CertificatePassword`) načtěte z chráněné konfigurace. Následující příkazy předpokládají již publikovaného hostitele.

```sh
export Agents__Enabled=true Agents__EnvironmentId=lab Agents__NodeName=P01
export Agents__NodeId=1b198c0c-2a06-4ded-bba4-b68230959d09
export Agents__Address=10.42.0.10 Agents__Port=7444
export Agents__ServerPfx=/etc/4open/agent-listener.pfx
export Agents__ClientCa=/etc/4open/client-ca.cer
dotnet FourOpen.Orchestrator.Host.dll --init-db
dotnet FourOpen.Orchestrator.Host.dll --approve-agent "$VERIFIED_SHA256"
dotnet FourOpen.Orchestrator.Host.dll
```

Inicializace doplní tabulky `AgentBindings` a `AgentProbes`. Před prvním startem nové verze s povoleným agentem ji po záloze spusťte i při přechodu z 0.4.2. Doplní sloupec `AgentBindings.PinnedJournalId` pro zachování vazby na deník při výměně certifikátu. Na `AgentProbes` potřebuje služba SELECT, INSERT a UPDATE. Správce zadává otisk lokálně, změna vazby a záznam `Agent.Binding` se uloží společně. Přístup k příkazům omezte pomocí práv operačního systému a databáze. Pro jeden uzel platí jediný otisk. Výměna otisku přeruší spojení, překryv dvou certifikátů pilot nepodporuje. Před změnou NodeId odvolejte původní uzel.

## 3. Spusťte pozorování na vzdáleném Linuxu

Na stroji s Docker Engine API 1.45 a pluginem Compose musí běžet kontejner `4open-patchsvr` s odpovídajícími štítky projektu `4open`, služby `patchsvr` a `oneoff=False`. Jiný projekt nastavte přes `PATCH_PROJECT`. Název kontejneru musí být `<projekt>-patchsvr`.

Připravte samostatný adresář přístupný UID 1654. Vložte do něj pouze `server-ca.cer` a `agent.pfx`. Ukázkový Compose používá PFX bez hesla s přístupem omezeným na identitu agenta. Pro PFX s heslem dodejte `Agent:CertificatePassword` z chráněné konfigurace. Neumisťujte klíče do repozitáře ani do kontextu sestavení.

```sh
export AGENT_ENDPOINT=https://orchestrator.lab.example:7444/agents/v1
export AGENT_ENVIRONMENT=lab AGENT_NODE_ID=1b198c0c-2a06-4ded-bba4-b68230959d09
export AGENT_IDENTITY_DIR=/etc/4open/agent
docker compose -f Servers/4OpenAgent/compose.yaml config --quiet
docker compose -f Servers/4OpenAgent/compose.yaml up -d --build
docker compose -f Servers/4OpenAgent/compose.yaml logs agent
```

V tomto základním profilu má přístup k Docker socketu jen pomocná služba `observer`. Připojení socketu s příznakem `ro` samo neomezuje metody Docker API. Proto jde o důvěryhodnou komponentu bez sítě, s režimem `CONTROL_OBSERVE_SERVICES=1` a vlastním svazkem. Agentovi nepřipojujte plný control-helper, Docker socket, přihlašovací údaje operátora ani databáze hry a Orchestratoru.

### Trvalý deník

Compose připojí samostatný pojmenovaný svazek `journal` do `/var/lib/4open-agent`. Mimo Compose nastavte `Agent__JournalDirectory` na absolutní cestu k trvalému místnímu adresáři dostupnému pouze účtu agenta (na Linuxu režim 0700). Neumisťujte sem certifikáty. Bez této volby nebo při chybě otevření deníku zůstane pouze pravidelné sledování. Starší agent 0.4.0 nadále hlásí stav.

Soubor `steps.db` obsahuje identitu uzlu a deníku, ID kroků a operací, otisky požadavků, časy a výsledky. Pravidelné snímky se do něj nezapisují. Neodstraňujte svazek při aktualizaci. Zálohujte konzistentní SQLite při zastaveném agentovi. Historie se automaticky nemaže. Sledujte velikost souboru a volné místo na disku.

## 4. Jednorázová kontrola Patch

### V aplikaci 4OpenAdmin

1. Otevřete **Instance** nebo v detailu vzdáleného Patch vyberte **Otevřít instanci a kontroly**. Pokud stránka chybí, zkontrolujte verzi a [oprávnění na hostiteli](../4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md).
2. Zkontrolujte čas posledního hlášení a místní deník. **Čitelný** znamená úspěšné čtení SQLite při hlášení. Zápis může stále selhat třeba při zaplnění disku. Agent 0.4.1 s identitou deníku umožňuje kontrolu se stavem **Bez ověření**. Při hlášení **Vyměněný** ověřte připojení původního svazku a postup obnovy. Nové kontroly z desktopu jsou pozastavené.
3. Vyberte **Ověřit Patch**. Vyčkejte na výsledek v historii. Horní panel dál ukazuje průběžné hlášení. Tlačítko **ID** u výsledku zobrazí identifikátory kontroly a kroku. Pomocí **Najít podle ID** lze podle ID kontroly dohledat i starší záznamy mimo posledních 20.
4. Po ztrátě odpovědi aplikace hledá původní kontrolu. Pokud ji server ani po třech úspěšných dotazech nenajde, před opuštěním vyhledávání si ID uložte. Ověřte ho později v historii nebo příkazem `--agent-result`. Každé další kliknutí na **Ověřit Patch** vytvoří novou žádost.

### Z konzole hostitele

Na hostiteli se stejnou konfigurací jako u `--approve-agent` vytvořte jedno ID operace a uschovejte ho. Příkaz lze použít i z jiného terminálu během běhu Orchestratoru. Oprávnění vyplývá z místního přístupu ke konfiguraci a databázi správy.

```sh
operation=$(uuidgen)
echo "$operation"
dotnet FourOpen.Orchestrator.Host.dll --probe-agent "$operation"
dotnet FourOpen.Orchestrator.Host.dll --agent-result "$operation"
```

První příkaz s tímto ID zapíše požadavek do fronty. Další použití stejného ID vrátí původní krok. `--agent-result` pouze čte uložený stav. Pokud odpověď vypadne, Orchestrator po obnovení ověřeného spojení sám požádá o výsledek přes `ReadStep`. Počkejte na další hlášení a použijte původní ID. Výsledek zachycuje okamžik měření a nemění aktuální přehled služeb.

| Stav | Význam a další postup |
|---|---|
| `Queued` | Čeká na čerstvé hlášení agenta s deníkem. Na zahájení má 30 sekund. |
| `Issued` | Odeslání je zaznamenané. Při ztrátě spojení obnovte síť a dostupnost původního deníku. |
| `Observed` | `patch` obsahuje Running nebo Stopped a `instance` identitu pozorovaného kontejneru. |
| `Unavailable` | Ověřte lokální observer a jeho socket. Výsledek neposkytuje důkaz o zastavení Patch. |
| `Expired` | Kontrola nezačala včas. Zkontrolujte hodiny obou strojů, dostupnost a verzi agenta. |
| `Unknown` | Chybí záznam nebo dokončený výsledek. Prověřte původní deník. Kontrola se sama neopakuje. |
| `Conflict` | Údaje kroku neodpovídají otisku. Porovnejte záznamy obou stran podle ID. |
| `BindingChanged` | Schválení uzlu se změnilo. Starší krok se novému uzlu nepředá. |
| `JournalChanged` | Změnila se identita deníku použitého při prvním odeslání pod tímto schválením. Obnovte původní deník nebo po prověření uzlu odvolejte vazbu a uzel znovu schvalte. |

Pro nové měření zvolte nové ID. Při obnově staré zálohy se stejnou identitou nemusí být ztráta novějších záznamů zjistitelná. Po ztrátě dat vždy ručně prověřte původní kroky a obnovte schválení uzlu.

## 5. Ověření a návrat

1. V přehledu služeb vyhledejte P01. Zkontrolujte odpověď Patch, proces a čas hlášení. Na této službě nejsou povoleny žádné zásahy, včetně ručního obnovení CT.
2. Zastavte pouze `observer`. Agent má hlásit neověřitelný proces, zatímco CT může dál odpovídat. Po obnovení pomocné služby ověřte nový stav.
3. Přerušte jen spojení na 7444. Při ztrátě hlášení se měření po 5 s považuje za zastaralé, po 10 s relace zanikne. Při oznámeném odpojení se stav zahodí ihned. Agent se připojuje znovu s prodlevou do 30 s. Posílá vždy celý stav po 2 s.
4. Ve stejné konfiguraci spusťte `dotnet FourOpen.Orchestrator.Host.dll --revoke-agent`. Registr se běžně čte každé 2 s. Po zjištění změny nebo chyby čtení server spojení ukončí. Po opětovném schválení musí přijít nový snímek. Samostatně vyzkoušejte nedostupnost CT při běžícím procesu.
5. Pro návrat odvolejte uzel, spusťte `docker compose -f Servers/4OpenAgent/compose.yaml down`, zastavte hostitele, obnovte původní topologii a nastavte `Agents__Enabled=false`. Před restartem ověřte, který správce může službu ovládat. Uzavřete port 7444. Ponechte obě tabulky i svazek deníku. Před návratem na 0.4.0 vyřešte otevřené kontroly.

## Plánovaná výměna klientského certifikátu

1. Dokončete kontroly Patch. Zajistěte, aby během výměny nikdo nezadal další kontrolu. Zachovejte uzel, adresář deníku a CA. Zkontrolujte platnost nového klientského certifikátu, EKU a oprávnění k souboru. Nezávisle ověřte oba otisky SHA-256 koncových certifikátů. Použijte 64 hexadecimálních znaků bez oddělovačů.
2. Na uzlu připravte nový PFX se stejným heslem v chráněném adresáři. Atomicky jím nahraďte původní soubor na stejné cestě. V Compose se připojuje celý adresář. Stávající spojení zatím používá původní certifikát. Při výpadku před schválením nového otisku se agent připojí až po dokončení výměny.
3. Na Orchestratoru se stejnou konfigurací spusťte následující příkaz.

```sh
dotnet FourOpen.Orchestrator.Host.dll --rotate-agent "$OLD_SHA256" "$NEW_SHA256"
```

4. Po načtení změny z registru hostitel ukončí starou relaci. Agent 0.4.3 při dalším připojení znovu načte PFX. U staršího agenta je nutný restart. Na stránce **Instance** ověřte čerstvý čas hlášení, čitelnost deníku a novou kontrolu. Pro návrat k dosud důvěryhodnému původnímu certifikátu opakujte postup s obrácenými otisky.

Při neshodě uzlu či původního otisku, shodných otiscích, čekající nebo vydané kontrole a nekonzistentní historii hostitel změnu odmítne. Při odmítnutí vraťte původní důvěryhodný soubor a ověřte příčinu. Při úspěchu se v jedné transakci změní otisk a revize, zachová se známé ID deníku a přibude audit `Agent.Binding / Rotated`. Pokud uzel zatím žádnou kontrolu nepřevzal, není ID deníku s čím porovnat.

`--approve-agent` se stejným otiskem už revizi nezmění. Přepsání aktivního otisku jiným tímto příkazem je zakázané. Při podezření na kompromitaci ihned použijte `--revoke-agent` i během kontroly. Odvolání ruší také vazbu na deník. Před novým schválením ověřte uzel, úložiště i všechny nedokončené kontroly nezávisle.

## Obnova po nedostupnosti deníku

Při dočasném výpadku úložiště za běhu vraťte původní svazek a přístupová práva. Agent ověřuje identitu deníku i oprávnění k adresáři. Když otevření při startu selže, agent pokračuje ve sledování a po každých pěti potvrzených hlášeních zkouší otevřít existující soubor. Po úspěchu naváže novou relaci. Tyto pokusy nezakládají náhradní databázi. Při prvním startu s prázdným adresářem vzniká nový deník, proto před restartem vždy ověřte připojený svazek. Stejné ID nezaručuje úplnost starší zálohy.

## Vývoj

```sh
dotnet build Servers/4OpenAgent/4OpenAgent.slnx -c Release
dotnet test Servers/4OpenOrchestrator/4OpenOrchestrator.slnx -c Release
dotnet test Tools/4OpenAdmin/4OpenAdmin.slnx -c Release
```

Testy hostitele ověřují skutečný WebSocket s mTLS, odvolání, pořadí snímků a časové limity. Linuxový test používá skutečný unixový socket a simulované odpovědi Docker Engine. Před provozním nasazením ještě ověřte dva oddělené stroje, skutečný Patch s launcherem, restart kontejnerů a delší výpadek VPN.

### Opakovatelná zkouška ve dvou kontejnerech

Na Linuxu s místním Dockerem, Pythonem 3, OpenSSL a .NET 10 spusťte z kořene repozitáře následující příkazy. Použijte nový adresář pro publikované soubory. Test vyžaduje místní připojení adresářů a síť Dockeru s IPv4.

```sh
lab=$(mktemp -d)
dotnet publish Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host -c Release -o "$lab/FourOpen.Orchestrator.Host"
dotnet publish Servers/4OpenAgent/FourOpen.Agent.Worker -c Release -o "$lab/FourOpen.Agent.Worker"
python3 Servers/4OpenAgent/test_recovery.py "$lab"
```

Skript používá výchozí obraz `mcr.microsoft.com/dotnet/aspnet:10.0`. Alternativní lokální obraz se stejným runtime a shellem lze nastavit pomocí `--image`. Vytvoří interní síť bez publikovaných portů, dočasnou CA, certifikáty a vlastní úložiště. Odpovědi observeru simuluje unixový socket. Test ověří výpadek observeru, výměnu PFX, násilné ukončení testovacího hostitele, návrat přístupu k deníku, odmítnutí náhradního deníku, obnovu původního souboru a shodu šesti ID provedených kroků na obou stranách. Po ukončení odstraní vlastní kontejnery a síť. Samostatně ověřte proces Patch, CT a VPN na cílových strojích.
