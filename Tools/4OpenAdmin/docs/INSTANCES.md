# Instance a jejich služby v 4OpenAdmin 0.6.0

[Infrastruktura instance](INFRASTRUCTURE.md) popisuje odečet systémových čítačů a práci s novým API.

Po přihlášení se sledováním služeb začínáte na [přehledu instance](DOMAINS.md). [Herní server](HERNI-SERVER.md) vyberte ze seznamu nebo z karet. Dohled agenta najdete v nabídce **Nástroje**.

V jednom okně pracujete s jednou instancí 4Open. Pro druhou spusťte 4OpenAdmin znovu a přihlaste se vlastním účtem. Stejný účet může mít souběžně otevřenou Prahu a Brno. Druhé přihlášení do Prahy server odmítne. Pro změnu instance ve stejném okně se odhlaste. Obnova po přerušení spojení zachová původní cíl.

## Co uvidí operátor

- Pokud [profil prostředí](../DISCOVERY.md) obsahuje `Instances`, vyberte instanci nad uživatelským jménem a dokončete přihlášení včetně případného MFA. Server vždy zkontroluje oprávnění.
- Bez seznamu v profilu získá klient povolené instance po ověření účtu. Jedinou otevře automaticky. Při více možnostech zvolte ve stejném formuláři **Instance** a **Otevřít instanci**.
- Na stránce **Dohled agenta** ověřte název, čas hlášení, stav deníku a historii. **Ověřit Patch** spustí jednorázové zjištění stavu, pokud to dovolují oprávnění a stav agenta.

Pokud je v instanci více služeb, zobrazí se **Služby instance**. Uvidíte název, typ, číslo a zařazení do skupiny. U Mapy je uveden také příslušný World. V režimu s výběrem instance přehled **Všechny služby** průběžně přijímá i měření pro všechny povolené skupiny. Při výpadku agenta zůstává stav procesu neověřený. CT může dál odpovídat. Přes **Historie kontrol** otevřete výsledky posledních měření.

## Kdy zapnout režim více instancí

Položky v `Agents:Nodes` omezí **všechny relace API v2** na zvoleného agenta, i při jediné položce. Agent sleduje kontejnery Login, Patch, TLog, World a Map. Jednorázovou kontrolu s deníkem podporuje Patch. Pro [ovládání procesů](REMOTE-CONTROL.md) povolte zásahy zvlášť. Globální správa, přístup ke společnému auditu a herní příkazy zůstávají vypnuté. Pokud potřebujete dosavadní správu všech služeb, ponechte konfiguraci bez `Nodes`. Původní režim bez agenta nebo s jedním agentem v `Agents:NodeId` zachovává jednu relaci na účet.

## Nastavení hostitele

1. Nechte doběhnout operace, zastavte hostitele, zálohujte databázi, konfiguraci, klíče a deníky. Nasaďte 0.6.0 na hostiteli, pomocných službách, agentech i klientech. Před prvním startem s výslednou konfigurací spusťte `dotnet FourOpen.Orchestrator.Host.dll --init-db`. Příkaz lze opakovat. Zachová schválení, vazbu na deník i starší kontroly.
2. Připravte pro každou instanci [agenta, observer a certifikáty](../../../Servers/4OpenAgent/README.md). Každý agent potřebuje vlastní klientský certifikát, vlastní trvalý adresář deníku a odpovídající `EnvironmentId` a `NodeId`. Oba se připojují ke stejnému Orchestratoru na privátním portu 7444 s mTLS. Klient dál používá HTTPS na portu 7443.
3. Následující části začleňte do konfigurace hostitele. Nahraďte příklady skutečnými hodnotami včetně otisků TLS jednotlivých služeb. Odeberte původní `Agents:NodeId` a `Agents:NodeName` včetně proměnných prostředí. Zkontrolujte výsledný seznam serverů po sloučení konfigurace.

```json
{
  "Agents": {
    "Enabled": true,
    "EnvironmentId": "lab",
    "Address": "10.42.0.10",
    "Port": 7444,
    "ServerPfx": "/etc/4open/agent-listener.pfx",
    "ClientCa": "/etc/4open/client-ca.cer",
    "Nodes": [
      {
        "NodeId": "1b198c0c-2a06-4ded-bba4-b68230959d09",
        "NodeName": "Praha-01",
        "PatchServerId": 1,
        "Services": [
          { "Kind": "Login", "Group": 0, "ServerId": 1, "Name": "Přihlášení" },
          { "Kind": "Patch", "Group": 0, "ServerId": 1, "Name": "Aktualizace" },
          { "Kind": "TLog",  "Group": 0, "ServerId": 1, "Name": "Herní záznamy" },
          { "Kind": "World", "Group": 1, "ServerId": 1 },
          { "Kind": "Map",   "Group": 1, "ServerId": 1, "Name": "Mapa 1" },
          { "Kind": "Map",   "Group": 1, "ServerId": 2, "Name": "Mapa 2" }
        ]
      },
      {
        "NodeId": "31f25514-62fa-4d4b-ad82-830b3d051475",
        "NodeName": "Brno-02",
        "PatchServerId": 2
      }
    ]
  },
  "Control": {
    "ConfiguredServersOnly": true,
    "Servers": [
      {
        "Group": 0,
        "Type": 5,
        "ServerId": 1,
        "Name": "TPATCH_01",
        "Host": "patch01.lab.example",
        "Port": 3717,
        "MonitorChannel": true,
        "PeerTls": {
          "CertificatePath": "/etc/4open/ct-control.pfx",
          "ServerName": "patch01.lab.example",
          "ServerSha256": "<SHA256 CT Patch 01>"
        }
      },
      {
        "Group": 0,
        "Type": 5,
        "ServerId": 2,
        "Name": "TPATCH_02",
        "Host": "patch02.lab.example",
        "Port": 3717,
        "MonitorChannel": true,
        "PeerTls": {
          "CertificatePath": "/etc/4open/ct-control.pfx",
          "ServerName": "patch02.lab.example",
          "ServerSha256": "<SHA256 CT Patch 02>"
        }
      }
    ]
  }
}
```

Každé `PatchServerId` musí mít právě jeden vzdálený protějšek v `Control:Servers` s odpovídajícím `ServerId`, skupinou 0, typem 5, zapnutým CT přes TLS a bez definice `Process`. V příkladu mají služby na Orchestratoru ID 1281 a 1282. Agent na svém stroji dál sleduje jediný místní Patch. Jména, GUID a čísla Patch musí být jedinečná. Při migraci původního agenta zachovejte jeho GUID a číslo 1. Před vyřazením odvolejte jeho certifikát. Nepřidělujte historické identifikátory jiné instanci.

## Proces, spojení a registrace

V základním příkladu výše sleduje agent v Praze šest kontejnerů a Orchestrator ověřuje přes CT pouze Patch. [Úplná ukázka hostitele](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/instances.example.json) přidává i ostatní CT trasy. V balíčku je pod názvem `instances.example.json`. Před použitím nastavte skutečné adresy, porty, vlastní certifikáty a odpovídající TLS na herních službách. Uvedené porty jsou příklady.

| V přehledu | Význam a další krok |
|---|---|
| Proces běží, CT odpojeno | Agent vidí běžící kontejner. Prověřte CT port, síť, certifikáty a protokol služby. |
| Zastaven | Docker potvrdil stav `exited` nebo `created`. Ověřte plán odstávky a logy služby. |
| Bez měření | Agent hlásí ostatní výsledky, ale pro tuto službu nedostal platná data. Zkontrolujte kontejner, štítky a socket observeru. |
| Zpoždění nebo neověřeno | Výsledek je starý nebo agent není dostupný. Počkejte na nové hlášení a zkontrolujte jeho čas. |
| CT nenastaveno | Průběžné sledování procesu funguje nezávisle na volitelném CT. |
| Ve Worldu chybí | Čerstvý seznam Worldu neobsahuje očekávané číslo Mapy. Ověřte číslo, skupinu a spojení se správným Worldem. |
| Registrace neověřena | World nedodal použitelný seznam registrací. Zkontrolujte CT Worldu a verzi jeho protokolu. |

Pro další kanál CT vložte do konkrétní služby `"Ct": { "Group": 1, "ServerId": 2 }`. Toto je adresa v `Control:Servers` na Orchestratoru. Typ vyplývá ze služby (Login 2, World 3, Map 4, TLog 7). V cílové položce nastavte `MonitorChannel` na `true`, doplňte `PeerTls` a vynechte `Process`. Každá trasa a vzdálený pár hostitele a portu musí být jedinečné. Pro Patch ponechte pouze `PatchServerId`. U více instancí mohou mít Mapy shodná místní čísla, zatímco CT trasy musí zůstat odlišné. Registrace se porovnává s místním číslem Mapy. Použijte správný World z téže instance.

### Přejímka po aktualizaci

1. V izolovaném projektu připravte služby podle [konvence jmen pro Docker](../../../Servers/4OpenAgent/README.md) a spusťte observer v režimu čtení všech služeb. Ponechte agentovi jen jeho unixový socket.
2. Ověřte samostatné hodnoty obou Map a správné počty hráčů u čerstvé registrace ve Worldu. Přerušte jen spojení CT a zkontrolujte, že proces zůstává označený podle měření agenta.
3. Přerušte přístup observeru k jedné službě. U ní očekávejte chybějící měření, ostatní výsledky se mají dál aktualizovat. Po výpadku agenta se starší výsledky nesmějí zobrazovat jako živé.
4. Zužte přístup účtu na skupinu 0. Ověřte zmizení Worldu a Map ze seznamu, diagnostiky i nových událostí dané relace.

## Změna seznamu služeb

V příkladu má Praha šest služeb, Brno používá starší konfiguraci s jediným Patchem. U původního režimu jednoho agenta lze seznam uvést v `Agents:Services`. V režimu více instancí patří seznam ke každé položce `Agents:Nodes`. Nastavení upravujte na hostiteli. Agent si sám služby neregistruje.

- `NodeId` je trvalé GUID instalace. `PatchServerId` identifikuje její CT trasu v prostředí. Vazba zůstává vyhrazená i po odebrání instance z konfigurace nebo odvolání certifikátu.
- Vynechaný seznam znamená pouze místní Patch 1. Explicitní seznam obsahuje 1 až 256 služeb, včetně právě jednoho Patch s místním `ServerId` 1. Login, Patch a TLog patří do skupiny 0. Každá neprázdná herní skupina 1 až 255 má právě jeden World a může obsahovat více Map. Čísla služeb jsou 1 až 255. Volitelný název má nejvýše 64 znaků.
- Typ, skupina a místní číslo tvoří uvnitř instance jedinečnou kombinaci. Orchestrator jí přidělí trvalé GUID. Přejmenování a změna pořadí zachovají identitu. Odebrání zneaktivní záznam, při návratu stejné kombinace se obnoví původní GUID. Pro skutečně jinou službu zvolte nové číslo. Existující Mapu nelze přiřadit jinému Worldu pod původní identitou.
- Po úpravě konfigurace restartujte hostitele. Změny seznamu se ukládají společně pro všechny instance. Změna názvu, zařazení nebo počtu služeb zvyšuje revizi dané instance. Pouhé přeuspořádání pořadí revizi nemění. Při konfliktu obnovte původní konfiguraci a zkontrolujte protokol hostitele. Pokud došlo před upgradem k opakovanému použití identifikátorů, porovnejte historii se zálohou. Starší databáze nemusí uchovávat původní přiřazení.
- Seznam zobrazený účtu se omezuje i podle `ServiceGroups`. Profil pro přihlášení obsahuje výběr instancí, služby zůstávají na hostiteli. Registrace dalších služeb zapíná jejich pozorování agentem. CT vyžaduje samostatnou trasu. Řízení procesů zůstává vypnuté.

## Přístup a registrace

Ověřte oprávnění `services.read`, `agents.read` a přístup ke skupině 0. Výchozí role 1 až 4 smějí číst, role 1 a 2 mají i `agents.probe`. Volitelná omezení v `AgentAccess` jsou průnikem seznamu pro roli a účtu operátora. Hodnotou je text s GUID oddělenými čárkami. Chybějící omezení ponechá všechny jinak povolené instance, prázdný řetězec nepovolí žádnou. Následující příklad omezí roli 4 na Prahu a konkrétní účet na dvě uvedené instance. Pokud účet patří do role 4, uvidí po ověření jen Prahu.

```json
{
  "AgentAccess": {
    "Roles": { "4": "1b198c0c-2a06-4ded-bba4-b68230959d09" },
    "Operators": {
      "f382d08e-9479-4c54-8802-684f234a3bf4": "1b198c0c-2a06-4ded-bba4-b68230959d09,31f25514-62fa-4d4b-ad82-830b3d051475"
    }
  }
}
```

Na hostiteli nezávisle ověřte SHA-256 klientských certifikátů agentů. Příkazy spusťte ve stejném pracovním adresáři se stejnou konfigurací a identitou jako služba.

```sh
dotnet FourOpen.Orchestrator.Host.dll --agent-node 1b198c0c-2a06-4ded-bba4-b68230959d09 --approve-agent "$PRAHA_SHA256"
dotnet FourOpen.Orchestrator.Host.dll --agent-node 31f25514-62fa-4d4b-ad82-830b3d051475 --approve-agent "$BRNO_SHA256"
dotnet FourOpen.Orchestrator.Host.dll --export-profile "4Open Lab" > 4openadmin.profiles.json
```

Také před `--probe-agent`, `--agent-result`, `--rotate-agent` a `--revoke-agent` uveďte `--agent-node GUID`. Podrobný postup najdete v návodu agenta. Spusťte jediného hostitele a příslušné agenty.

Exportovaný [profil](../4openadmin.instances.example.json) obsahuje názvy a identifikátory všech nakonfigurovaných instancí. Každý se čtením souboru je uvidí před přihlášením. Profil distribuujte důvěryhodnou cestou. Podle potřeby omezte jeho seznam nebo vynechte celé pole `Instances` pro výběr až po ověření účtu. Po změně topologie profil obnovte. Úprava profilu nezakládá oprávnění.

## Přejímka

Přihlaste se jedním účtem ve dvou oknech, každé k jiné instanci. Porovnejte hlášení s místními procesy a spojením CT. Vyžádejte kontrolu v Praze a zkuste vyhledat její ID v Brně. Výsledek musí zůstat pouze v Praze. Přerušte spojení jednoho agenta a ověřte, že druhý dál hlásí svůj stav. Po obnově ověřte původní název v každém okně. Vyzkoušejte zamítnutí druhého přihlášení ke stejné instanci a odebrání přístupu k jedné z nich.
