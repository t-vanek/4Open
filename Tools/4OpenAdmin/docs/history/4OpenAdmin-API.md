# 4OpenAdmin.Client — návrh komunikační knihovny

Stav dokumentu je návrh veřejného API pro .NET 10. Cílem první verze je přihlášení, úplný přehled služeb a průběžný monitoring v klientovi bez grafického rozhraní. Přenos po síti zůstává kompatibilní s 4Open v revizi [590d54d](https://github.com/t-vanek/4Open/tree/590d54df36d62dac6861b88d6d06abecfbf8d85f).

## Hranice odpovědnosti

| Část | Odpovědnost |
|---|---|
| 4OpenAdmin.Desktop | Avalonia, obsluha ovládacích prvků a aktualizace na vlákně UI |
| 4OpenAdmin.Core | Profily, historie, potvrzení akcí, pravidla pro skupinové operace |
| 4OpenAdmin.Client | Relace, oprávnění klienta, přenos, typované operace a aktuální obraz infrastruktury |
| TControl.Protocol | Sdílené konstanty, hlavička, rámování TCP, zápis dat a vybrané datové modely |
| TControlSvr.Net | Autentizace, závazná autorizace, provedení a směrování operací |

Nový projekt navrhuji umístit do `Tools/4OpenAdmin/src/4OpenAdmin.Client`. Má jedinou projektovou závislost na `Servers/TControlSvr.Net/TControl.Protocol`. Třídy serveru používá jen integrační testovací host. Přes veřejné rozhraní neprocházejí čísla paketů, SQL, sockety ani typy Avalonie. Nový síťový proces by v první verzi nepřinesl potřebnou funkci.

## Veřejná smlouva pro první verzi

Následující deklarace popisují návrh. V aplikaci bude každý otevřený profil vlastnit samostatnou relaci. Klient je továrna, která si neuchovává heslo.

```csharp
using System.Collections.Immutable;

namespace FourOpen.Admin.Client;

public sealed record ControlEndpoint(string Host, int Port = 3615);
public enum LoginMode { ReadOnly, Operator }
public enum AdminRole : byte
{
    All = 1, Control, User, Service, GmLevel1, GmLevel2, GmLevel3
}
public sealed record SessionInfo(LoginMode Mode, AdminRole Role, uint? ManagerId);
public readonly record struct ServiceId(uint Value);
public sealed record ServiceInfo(ServiceId Id, byte GroupId, byte TypeId,
    byte InstanceId, byte MachineId, string Name, uint StatusCode);
public sealed record ServiceSample(uint Sessions, uint Users, uint ActiveUsers,
    uint PeakUsers, DateTimeOffset? PeakAt, uint PingMs, uint StopCount,
    DateTimeOffset? LastStopAt, DateTimeOffset ReceivedAt);
public sealed record MachineSample(uint Cpu, uint Memory, float Network,
    DateTimeOffset ReceivedAt);
public sealed record ClusterSnapshot(
    long Revision, DateTimeOffset StatusReceivedAt, bool AutoStart,
    ImmutableDictionary<byte, string> Groups,
    ImmutableDictionary<byte, string> Machines,
    ImmutableDictionary<byte, string> ServiceTypes,
    ImmutableDictionary<ServiceId, ServiceInfo> Services,
    ImmutableDictionary<ServiceId, ServiceSample> ServiceSamples,
    ImmutableDictionary<byte, MachineSample> MachineSamples);

public interface IAdminClient
{
    Task<IAdminSession> ConnectAsync(ControlEndpoint endpoint,
        string userName, ReadOnlyMemory<char> password, LoginMode mode,
        CancellationToken cancellationToken = default);
}

public interface IAdminSession : IAsyncDisposable
{
    SessionInfo Info { get; }
    ClusterSnapshot Current { get; }
    Task<SessionEnd> Completion { get; }
    Task<ClusterSnapshot> RefreshServicesAsync(
        CancellationToken cancellationToken = default);
    IAsyncEnumerable<ClusterSnapshot> WatchAsync(
        CancellationToken cancellationToken = default);
}

public enum SessionEnd { Disposed, RemoteClosed, TransportError, ProtocolError, Timeout }
```

### Příklad použití v diagnostickém klientovi

```csharp
await using var session = await client.ConnectAsync(
    new ControlEndpoint("127.0.0.1"), userName, password, LoginMode.ReadOnly, ct);

await foreach (var snapshot in session.WatchAsync(ct))
    Console.WriteLine($"Revize {snapshot.Revision}, služeb {snapshot.Services.Count}");

var reason = await session.Completion;
```

### Chování API

- `ConnectAsync` vrátí použitelnou relaci až po přijetí seznamů skupin, strojů, typů, nastavení automatického startu a prvního přehledu služeb. Prázdný přijatý seznam je platný. Metriky mohou přijít později. Při chybě nebo zrušení inicializace klient spojení uzavře.
- Neplatný vstup znamená `ArgumentException`, výslovné odmítnutí přihlášení `AuthenticationException`, neplatná data `InvalidDataException`, chybu spojení `IOException`, překročení limitu `TimeoutException` a zrušení volajícím `OperationCanceledException`. Pouhé zavření spojení není důkaz chybného hesla.
- `Current` je poslední neměnný snímek. `WatchAsync` předá při přihlášení odběratele aktuální snímek a pak novější revize. Každý odběratel má vlastní frontu délky jedna. Pomalejší vykreslování smí přeskočit mezilehlé snímky. Výsledky příkazů se touto frontou nepřenášejí.
- `RefreshServicesAsync` sdružuje souběžné žádosti do jediného dotazu na seznam služeb. Vrací stav po přijetí odpovědi. Pro ostatní číselníky protokol poskytuje úvodní přenos při přihlášení. Zrušení čekání jednotlivého volajícího nezruší sdílený dotaz.
- Po ukončení spojení se dokončí `Completion`, skončí odběry a další příkazy jsou zakázané. Poslední snímek slouží pouze jako historie. `DisposeAsync` je opakovatelné a ukončí čtení i zápis. Nové spojení vždy dostane vlastní fronty, čítač revizí a oprávnění.

## Tok dat a omezení serveru

1. Jedna relace vlastní TCP spojení, jednu čtecí smyčku a jednu frontu zápisu s omezenou kapacitou. Při naplnění fronty odesílatel čeká s časovým limitem. Příchozí zprávy zpracovává jediný správce stavu v pořadí příjmu.
2. Klient vybere `CT_STLOGIN_REQ` nebo `CT_OPLOGIN_REQ`. V režimu čtení je `ManagerId` prázdné. Operátor obdrží ID od Controlu. Druhé přihlášení téhož operátora může ukončit obě spojení. Obnova zůstane v první verzi ruční.
3. Po úspěchu klient pošle `CT_SERVICESTAT_REQ`. Úvodní seznamy ukládá podle druhu zprávy. Změny stavu a přijaté vzorky průběžně zapracovává podle ID služby. Název služby není klíč. Vzorky přijaté před seznamem dočasně podrží s limitem a při sestavení snímku vyřadí neznámé položky.
4. V režimu čtení lze po přihlášení aktivně vyžádat pouze seznam služeb. Dostupnost údajů se liší podle role. Control například zasílá vzorky stroje jen rolím 1 až 4. Chybějící měření nemá hodnotu nula. Čas posledního vzorku je samostatný pro každý zdroj.
5. TCP přenáší 16bajtovou hlavičku a tělo. Přijatelné délky celého paketu jsou 16 až 65 534 bajtů podle aktuálního PacketFramer. Kódování Latin-1 musí odmítnout nepřevoditelný text. Před zápisem se ověří velikost, při čtení délky i úplnost polí. Výchozí PacketReader vrací při nedostatku dat nuly, proto klient vyžaduje přísné čtení. Chybná odpověď nesmí změnit původní snímek.
6. Přihlášení a data manager protokolu putují otevřeně. Provoz předpokládá localhost nebo zabezpečený tunel. Klient nebude ukládat hesla, zapisovat obsah přihlašovacích zpráv do logu ani automaticky přehrávat změny.

## Další etapa — řízení služeb

Pro další verzi počítám se samostatnou službou dostupnou přes `session.Services`. Následující operace nejsou součástí první verze.

```csharp
public enum CommandOutcome { Sent, Confirmed, Rejected, Unknown }
public sealed record CommandResult(Guid LocalId, CommandOutcome Outcome,
    string? ReasonCode);

public interface IServiceControl
{
    Task<CommandResult> StartAsync(ServiceId id, CancellationToken ct = default);
    Task<CommandResult> StopAsync(ServiceId id, CancellationToken ct = default);
    Task<CommandResult> ReconnectMonitorAsync(ServiceId id, CancellationToken ct = default);
    Task<CommandResult> SetAutoStartAsync(bool enabled, CancellationToken ct = default);
    Task<CommandResult> ClearStatisticsAsync(CancellationToken ct = default);
}
```

- Lokální ID je určeno pro evidenci. Control je v odpovědi nevrací. Obecné odmítnutí oprávnění také neobsahuje ID původního příkazu. Změny se provádějí postupně. Pozdní nebo nejednoznačná odpověď nesmí potvrdit jinou operaci. Po vypršení limitu s nevyřízenou odpovědí se před dalším zaměnitelným požadavkem obnoví relace.
- Start a stop se potvrdí až ověřením požadovaného stavu konkrétní služby. Samotný návratový bajt je nejednoznačný. Reconnect se týká monitorovacího spojení a bez potvrzení vrací pouze `Sent`. Ztráta spojení po potenciálním zápisu vrací `Unknown`. Příkaz se sám neopakuje.
- Přenos souboru bude samostatná operace s průběhem. Control povoluje jediný aktivní přenos napříč správci. Zrušení nemá samostatné potvrzení. Pokud se ztratí poslední odpověď, klient nesmí oznámit úspěch ani automaticky zopakovat přenos.
- Další rozšíření budou pokrývat správu hráčů, světa, eventů, dárků a verzí. [Seznam všech 41 požadavků](Happy-migrace.md) zachycuje rozsah celého projektu.

## Podmínky přijetí první verze

| Test | Očekávaný výsledek |
|---|---|
| Operátor a čtenář proti izolovanému Controlu | Správná role, režim a přítomnost ID |
| Přerušení přihlášení nebo chybějící část topologie | Časově omezené ukončení bez poloviční relace |
| Rozdělené i sloučené TCP zprávy, neúplné pole, hraniční velikosti | Přesné složení platných dat a odmítnutí poškozených |
| Dva odběratelé, jeden pomalý | Oba obdrží aktuální snímek, čtení sítě pokračuje |
| Metrika před seznamem, chybějící vzorek, prázdný seznam | Korektní stav bez smyšlených nul |
| Souběžné obnovení seznamu a odpojení | Jedna žádost, žádná neukončená čekání |
| Nová relace po odpojení | Žádná data ani oprávnění z minulé relace |

### Ověřené podklady v 4Open

- [Přihlášení, topologie, řízení procesů a metriky](https://github.com/t-vanek/4Open/blob/590d54df36d62dac6861b88d6d06abecfbf8d85f/Servers/TControlSvr.Net/TControl.Server/Control/ControlService.Manager.cs)
- [Výběr operací podle role a rozesílání událostí](https://github.com/t-vanek/4Open/blob/590d54df36d62dac6861b88d6d06abecfbf8d85f/Servers/TControlSvr.Net/TControl.Server/Control/ControlService.cs)
- [Přenos souborů a verze](https://github.com/t-vanek/4Open/blob/590d54df36d62dac6861b88d6d06abecfbf8d85f/Servers/TControlSvr.Net/TControl.Server/Control/ControlService.Patch.cs)
- [Sdílený protokol](https://github.com/t-vanek/4Open/tree/590d54df36d62dac6861b88d6d06abecfbf8d85f/Servers/TControlSvr.Net/TControl.Protocol)
- [Izolovaný C# host pro integrační testy](https://github.com/t-vanek/4Open/blob/590d54df36d62dac6861b88d6d06abecfbf8d85f/Tools/Happy.Rust/tests/interop/Program.cs)
