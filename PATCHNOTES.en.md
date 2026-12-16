<h1 align="center">4Open</h1>

<p align="center">
  <strong>Release notes</strong><br>
  <a href="PATCHNOTES.md">Čeština</a> · <strong>English</strong>
</p>

<p align="center">
  <a href="README.en.md">Back to README</a> ·
  <a href="INSTALLATION.en.md">Installation guide</a>
</p>

**October 25 – December 15, 2026 · Client through GRAFIKA 4.12 · .NET server**

The Windows client now runs exclusively on **64-bit systems**. The optional modern graphics mode adds dynamic shadows, water reflections and wind animation for vegetation. Regular teleports no longer replay the opening cutscene. On two tested routes, loading the destination map alone took 93–110 ms, down from 625–1,125 ms.

[GRAFIKA 4.12](#grafika-412) · [GRAFIKA 4.8.2](#grafika-482) · [For players](#notes-players) · [Added](#notes-added) · [Fixed](#notes-fixed) · [Performance](#notes-performance) · [Removed](#notes-removed) · [Servers and tools](#notes-servers) · [4OpenAdmin 0.6.3](#4openadmin-063) · [4OpenAdmin 0.6.2](#4openadmin-062) · [Limitations](#notes-limits) · [History](#notes-history)

<a name="grafika-412"></a>

## GRAFIKA 4.12 · Characters, equipment and shadows

In modern DirectX 12 mode, nearby characters outdoors receive soft light from the sky. The lighting follows the animated surface and fades with distance. Attached equipment gets a broad sky reflection. Armor built into the body mesh shares the character's lighting.

Nearby shadows retain finer details. Ambient occlusion (SSAO) darkens clothing folds less aggressively. Shadow map resolution and sample counts remain unchanged.

### 4.11.1 · Crash fix when changing resolution

The client finishes the frame before switching resolution and updates the camera and interface dimensions only after the switch succeeds. It preserves the viewing direction and zoom level. We also fixed a DirectX 12 issue where an empty texture slot could still reference a previously used texture.

The live client completed four switches between 3440 × 1440 and 1920 × 1080 with FXAA and SMAA. In 4.12, a separate test completed another 24 switches on the GPU and 24 on WARP without validation errors. Losing the graphics device still requires a client restart.

### 4.11 · Antialiasing and model detail transitions

In the **Grafika** (Graphics) tab, choose **FXAA**, **SMAA 1x** or turn antialiasing off. Low keeps it off and the other presets use FXAA. Names and the interface render after world antialiasing. Models switch back and forth less often when the camera moves near a detail threshold.

We measured three one-minute runs per method and resolution on the same camera path with the Ultra preset and a 144 FPS cap. The table shows the median of the three 99th-percentile GPU times (P99). Lower is better.

| Resolution | FXAA | SMAA 1x |
|---|---:|---:|
| 3440 × 1440 | 4.058 ms | 4.245 ms |
| 1920 × 1080 | 2.767 ms | 2.584 ms |

At 3440 × 1440, SMAA added 0.187 ms on the test machine. At 1080p the ranges overlapped and FXAA performed better in two of the three pairs. The lower median for SMAA at 1080p does not establish a consistent advantage.

### 4.10 · Shadows when turning the camera

A nearby shadow can remain on the ground when a tree or another loaded static object moves out of view. We also corrected an offset along shadow edges and aligned the shading of characters and attached equipment.

### 4.9 · Terrain and water

Terrain reflects less glare in sunlight. We adjusted texture filtering for repeating surface details. Where a scene reflection is unavailable, the water near the horizon picks up the map's fog color.

### Client security and documentation

- We removed a DLL disguised as `MON113.TAC` from the Windows package. Pre-deployment checks verify executables, imported assets and all 18 original MON113 animations in the Gameforge archive.
- The client no longer runs commands from `Event.loc`, downloads remote cloak images or installs a global keyboard hook. We restricted web link destinations and removed unused hardware identification and email components.
- The [project overview](README.en.md), [installation guide](INSTALLATION.en.md) and release notes are available in Czech and English. The README clarifies the project's community goal.

<a name="grafika-482"></a>

## GRAFIKA 4.8.2 · Graphics and interface settings

Open **Nastavení** (Settings) to change these options without editing `config.ini`. Version 4.8 added **Grafika** (Graphics) alongside **Hra** (Game) and **Systém** (System). Version 4.8.2 adds **Rozhraní** (Interface).

### Graphics

- **Device and DirectX.** Choose GPU rendering or Microsoft WARP software rendering on the CPU, and DirectX 11 or 12. WARP is slower and mainly useful for troubleshooting. The footer shows the active device.
- **Mode and quality.** DirectX 12 lets you switch between classic and modern graphics while playing. DirectX 11 uses classic mode. Low, Medium, High and Ultra presets preserve your Custom settings, exposure and FPS cap.
- **Effects.** Adjust CSM shadow quality and range, SSAO, water, wind, FXAA, bloom and exposure. A separate switch next to FXAA controls simple shadows beneath characters.
- **Frame rate.** VSync sits beside the FPS cap. The cap applies in menus too. Choose a preset from 30 to 360 FPS or leave the frame rate uncapped.

### Interface

- **Monster names.** Group identical labels, change the distance threshold and grouping strength, or turn grouping off. Changes apply immediately.
- **Fonts.** Choose a font, adjust its size from 90% to 120% and preview smoothing on Czech text. **Výchozí písmo** (Default font) restores the original settings in the preview. Select **Uložit písmo** (Save font) to keep your changes.
- **Layouts.** **Obnovit chat** (Reset chat) restores the default chat windows, tabs and filters. **Obnovit panely** (Reset panels) returns the action bars, gauges, minimap, quest tracker and inventory windows to their original positions. Each action requires confirmation and leaves the other layout intact.

**Restart the client** to apply device, DirectX, VSync and saved font changes.

### Fixes and verification

- The client reuses shadow maps and reflection textures when switching modes and presets. In a gameplay test, switching from Custom to Low twice no longer triggered the previously observed DirectX 12 error.
- Fixed issues with closing the client during loading, font smoothing and text wrapping on the login button at larger font sizes. Reloading a saved layout no longer duplicates detached chat windows.
- Tests on a separate configuration verified persistence after restart, cancellation and confirmation of each layout reset, and restoring default chat from three detached windows.

### In-game measurement

At 3,440 × 1,440 on a GPU with DirectX 12 and a 144 FPS cap, the client averaged **142.9 FPS** during the first uninterrupted foreground interval after entering the world. The sample covered 8,036 frames in 56.25 seconds. 99% of frames took at most 8.09 ms. Two frames exceeded 100 ms (114.4 and 129.1 ms). The initial 525.9 ms world-entry frame was excluded from the average.

## GRAFIKA 4.7.6 · Smoother rendering

The client groups rendering passes and checks which commands the GPU has completed before reusing graphics memory. In the 4.7.4 benchmark, the CPU waited up to 26 times in a single frame. After the change in 4.7.5, the CPU waited at most once per frame. A follow-up run in 4.7.6 confirmed that result.

### In-game comparison

The test ran on Windows x64 at 3,440 × 1,440 with modern graphics and Direct3D 12. After an eight-second warm-up, the client alternated between uncapped rendering and a 240 FPS target over eight 15-second intervals. The table covers the six complete intervals when the game stayed in the foreground for 90 seconds, with 45 seconds in each mode.

| Mode | Frames | Average FPS | 99th percentile frame time | Longest frame | Longest CPU wait for GPU |
|---|---:|---:|---:|---:|---:|
| Uncapped | 23,600 | 524.4 | 4.13 ms | 12.52 ms | 0.473 ms |
| 240 FPS target | 10,284 | 228.5 | 5.44 ms | 29.37 ms | 0.000 ms |

During those 90 seconds, no CPU wait for the GPU exceeded 16.67 ms. Preparing graphics buffers contributed to the longest frame. The number of visible objects varied between intervals. Normal launches retain the existing FPS settings.

Benchmark mode now reports GPU rendering time, CPU wait time and frame presentation time separately. It also reports the percentage of frames recorded while the game was in the foreground. The [benchmark guide](Client/BUILD-CMAKE.md) explains how to run the optional frame pacing comparison.

<a name="notes-players"></a>

## Changes for players

- **Launching the game.** The Windows launcher locates `Game/x64/TClient.exe` and verifies that the client is 64-bit. Game data and settings stay in `Game`.
- **Graphics options.** Classic rendering remains available. Optional modern effects require Windows x64 and Direct3D 12. World effects leave the login screen, text and game interface untouched.
- **Progression.** New characters start at level 1 with no faction affiliation. The level cap is 140 for players and 20 for companions.
- **Login.** Players who enable two-factor authentication can enter a six-digit code sent by email. Returning to character selection with a valid session no longer requires another code.

<a name="notes-added"></a>

## Added

### Graphics and environment

- Two cascades of dynamic sunlight shadows (CSM) with a smooth transition between near and distant regions. Characters and vegetation cast shadows.
- Contact shadows beneath characters and subtle darkening where surfaces meet (SSAO).
- Lighting calculations in linear color space, bloom, FXAA and tone mapping from high dynamic range to SDR. The display stays in SDR mode.
- Water reflections and refraction based on the visible scene. Reflections fade near the screen edges.
- Wind animation for selected vegetation and its shadows. Outdoor fog varies with distance.

### Quests, world and Czech interface

- Additional maps, objects, game data tables, navigation data, Czech text and dictionaries for further translations.
- Previews of up to nine quest rewards, additional NPC dialogue and regional delivery quests.
- Restored six event missions in Gor, **Trojstranný pakt** (Tripartite Pact), the awakening quest and introductory training. Five more missions have working reconstructions.
- Restored training registration in Gripan and added starting skills based on the available sources.
- Configurable welcome mail for new characters. It is off by default and does not apply retroactively to existing characters.

### Accounts, multiplayer and administration

- Optional email verification at login, with the option to retry the code in the client.
- Persistent storage for account security codes and lockouts after repeated failed attempts. Unlocking applies only to the current session.
- Private room rentals, invitation validation and automatic room release when players leave, the rental expires or the server restarts.
- Custom cloak management, guild cloak registration and medal bundle exchanges.
- Travel between channels handled by the Map server.

<a name="notes-fixed"></a>

## Fixed

### Character, equipment and building rendering

- **Translucent blacksmith shop and missing walls.** Scene objects write depth correctly again. The walls and roof hide the interior, and the renderer restores the previous settings after drawing.
- **Flickering surfaces and shadows.** Adjusted shadow map sampling and how shadows meet surfaces. An in-game check showed no further flicker on a stationary character.
- **Hair, outlines and equipment.** Each model part uses the correct set of skeletal transforms. Rigid equipment inherits the character's lighting. Adjusted highlights make individual triangles less visible.
- **Riding.** The mount renders the rider at the saddle. A separate pass should no longer draw the same character a second time.
- **Wind.** Material selection limits movement to verified vegetation. During a camp check, leaves moved while the walls and fence stayed still.
- **Water and fog.** Reduced banding on distant water, distorted silhouettes near water, dark patches and excessive outlines. Distant ridges and outdoor fog render separately from nearby objects.

### Teleports and movement

- Regular travel no longer replays opening cutscenes. The appropriate scenes still play when leaving the tutorial or completing a valid faction change.
- A rejected faction change no longer affects the next portal. Moving a companion or summoned creature leaves the player's pending cutscene intact.
- The server discards stale fall reports after teleports, channel changes or travel through peaceful areas.
- After a successful hit, movement skills now trigger a return, teleport or forced movement according to the target and map rules.
- Fixed companion travel timers and the destinations of two Gor portals leading to the second guard post and Marka's hideout.

### Quests, crafting and navigation

- Corrected references to NPCs who offer quests and accept turn-ins. The Gor review covered **244 definitions** and corrected **80 markers across 40 quests**.
- Houba once again offers and accepts three missions in Tebekut. Players turn in *Diannina přeměna* (Dianna's Transformation) to Karl.
- Crafting consumes materials from the inventory. Players can obtain quest items independently of a merchant's stock. An unknown quest ID no longer bypasses payment.
- Fixed outdated dialogue options, pop-up handling and checks for NPC map and faction membership.
- Adjusted the placement of selected NPCs and Marka's spawn point. Changes to Moray's combat stats apply to training and leave game-wide damage unchanged.

### Combat, loot and progression

- Corrected checks for learned skills, required equipment, ammunition and active effects. Skill 201 once again checks for the required effect on the target.
- Fixed equipment wear during attacks and defense, as well as communication of life drain and reflected damage results between servers.
- Fixed how players receive credit for damage dealt to monsters and how colors vary by viewer.
- Picking up a single item and choosing **Loot All** now follow the same rules for loot access and party money distribution.
- Corrected experience thresholds at login and reconnection. Experience and soul gauge calculations now handle missing data and numeric overflow.
- Corrected monster levels and HP, shop inventories, faction restrictions on items and starting character profiles using the available evidence.
- The 64-bit client sends the correct number of IDs when purchasing or renewing a guild skill.

### Saving, mail and inventory

- The server records character changes in a persistent SQL queue. Added recovery for character state, quests in progress and occupied territories.
- In-game mail and reward delivery now keep persistent processing records. Repeated requests can detect rewards already issued.
- Prepared a database fix for items that an older server saved outside visible container slots. The fix preserves the items.
- Cloak payments, ownership changes and medal exchanges now run in a single transaction.

<a name="notes-performance"></a>

## Performance and loading

- The client loads terrain collision data in a single file read. The original client made **778,832 reads** in one measured interval. A new index locates cells directly in the loaded data.
- Navigation expands only the selected route. In one area, this avoids creating more than 310,000 individual routes on entry. Threads share prepared data without rebuilding the entire table.
- The reader also supports eight older collision files that lack a region ID in the header.
- Direct3D 12 reuses memory for texture and geometry uploads. The client releases resources from completed transfers sooner and processes only the required area when copying a small terrain patch.
- The client reuses calculations for objects that share the same camera view. It prepares some character panel text and images over several frames.

### GRAFIKA 4.7.3 · Map loading benchmarks

The comparison used versions 4.7.2 and 4.7.3 on the same Windows x64 PC with Direct3D 12 and modern graphics. The player traveled through five portals. Two destinations matched the previous benchmark. Map loading time starts when the client releases the previous area and ends when the destination finishes loading.

| Measurement | 4.7.2 | 4.7.3 |
|---|---:|---:|
| Map load at X 2,851, Z 5,005 | 625 ms | 110, 94 and 93 ms |
| Map load at X 1,541, Z 4,360 | 1,109 and 1,125 ms | 109 ms |
| First interval on entering the world | 961.39 ms | 537.22 ms |
| Longest frame with a terrain rebuild, excluding world entry | 77.27 ms across 44 frames | 23.35 ms across 91 frames |

On a third route, the map loaded in **78 ms**. The first interval after teleporting took 128–266 ms in total, including other client work. Map loading accounts for only part of that interval.

The **original 524 ms stall** occurred in version 4.7.1. It did not recur on returning to the world in the new run. Directly measured terrain work accounted for 3.64 ms of the original frame. The old recording did not time waits for the loading thread separately, so the exact contribution of each cause remains unknown.

- **During the first 115 seconds of recording**, before a concurrent client build started, the game rendered 31,241 frames excluding world entry. It averaged 335.8 FPS, and 99% of frames took at most 6.75 ms.
- **Over the full test**, the game rendered 97,508 in-world frames excluding entry. It averaged 335.3 FPS, and 99% of frames took at most 12.62 ms. A concurrent client build affected part of the test.
- The recording showed no texture upload errors, skipped draws or duplicate draws of the player in the main color pass. The client exited with code 0.
- Support for legacy collision files came after the test. A separate check compared all 145 TMH files and 104 PND files, covering 9,551,984 cells and 4,702,801 routes. The final build passed x64 verification and was deployed locally. The in-game measurements predate this final change.

<a name="notes-removed"></a>

## Removed

- Support for the 32-bit Windows client, Win32 projects and the option to launch the old 32-bit executable through the updated launchers.
- Direct3D 9 rendering, its original shaders, client dependencies on D3D9 and D3DX9, and SDL's attempt to load Direct3D 9 during graphics adapter detection.
- The old `4Story.exe`, an obsolete shortcut and local 32-bit copies of `GdiPlus.dll` and `dbghelp.dll` from the game folder.
- An exception in the legacy character save procedure that granted a private gift based on character name.

<a name="notes-servers"></a>

## Servers, tools and operations

- **Docker.** The local setup includes Login, World, Map, Control and Patch, plus SQL Server and Mailpit for test email. Added reusable TLS certificates, a recovery procedure and deployment documentation.
- **Service management.** [4OpenAdmin](#4openadmin-052) connects to 4OpenOrchestrator over HTTPS. The Rust console Happy uses the original Control TCP interface. Process management supports graceful shutdown, recovery after restart and operator permission checks.
- **Login.** The Map server verifies character ownership. Internal control connections authenticate both endpoints with TLS. Updated the cryptography dependency in the database projects.
- **Networking and database.** The server batches outgoing messages, limits queues for slow connections and uses new login indexes. It loads character appearances in batches. Migrations 023–061 accompany these changes.
- **Builds and diagnostics.** Fixed client builds on localized Windows installations, resource loading and address storage in 64-bit crash dumps. The build checks the target architecture and verifies that the client has no Direct3D 9 dependencies.
- **Client settings.** Updated branding text, local connection settings, renderer selection, and chat and inventory layouts. The changes cover ultrawide displays at 3,440 × 1,440.
- **Data checks.** Added tools for comparing client files, exporting audio, translating text, tracking the sources of restored data and checking differences against the reference client. Added tracking for the imported object package on Windows.
- **Profiling.** Graphics comparison tools record frame times, texture uploads, UI preparation, character rendering and now also time spent waiting for map objects to load.

## 4OpenAdmin · upcoming changes

### Instance terminal

- `verify` separates execution from service readiness. A missing Map registration stays visible after a restart completes. Tab and Shift+Tab cycle through suggestions. Ctrl+R searches command history.
- The terminal accepts 16 English commands. Try `status`, `players`, `log --level warn` or `operations`. Press F1 for help and Tab for completion. `start`, `stop` and `restart` show an impact preview. Use `confirm <code>` to approve the plan or `cancel` to discard it.
- One full-width terminal shows service status and operation progress. The desktop no longer shows the Tools menu, navigation, notification bell, dashboards or administration forms. Sign out from the header. The status bar shows player counts and how many services need attention. A Map registration check after a World restart appears under both services. Select a row to inspect its details and show related events for the same operation.
- The status bar shows keyboard shortcuts as keycaps. F8 pauses or resumes the feed, Ctrl+F opens search and F1 shows temporary help. Esc closes the active view or cancels a preview.
- Press Ctrl+Shift+E to copy the filtered feed or export it as TXT or JSON. Clearing the entire session feed now requires confirmation.

<a name="4openadmin-063"></a>

### 4OpenAdmin 0.6.3 · Operations console and service readiness

- The [operations console](Tools/4OpenAdmin/docs/DOMAINS.md) opens after sign-in. Select a service in the control panel on the left. Review and confirm commands directly from the console and follow progress below the timestamped output. The console is the top level of navigation. Click the instance name to open its overview. F12 or Alt+Home returns to the console. You can pause, search and copy the output.
- Follow each step after confirming a command. Hide the progress panel to continue working. Longer checks update a single notification.
- Orchestrator verifies the process, service response and Map registrations in World. The panel identifies missing Maps. History retains the checks separately from the command result.
- [Upgrade](Tools/4OpenAdmin/docs/REMOTE-CONTROL.md) 4OpenAdmin and 4OpenOrchestrator to 0.6.3. Stop the host, back up the control database and run `--init-db`. 4OpenAgent 0.6.1 remains compatible.

<a name="4openadmin-062"></a>

### 4OpenAdmin 0.6.2 · Service management panel

- Open **Spravovat** from any service tab to review recovery and maintenance settings or choose a manual action. The side panel shows the target, impact and remaining time before confirmation.
- The overview suggests the next step for the current state. A Map waiting for World links to its own game world. An expired preview requires a fresh review.
- Switch services using the sidebar or the **Služby** breadcrumb in narrow windows. [Client 0.6.2](Tools/4OpenAdmin/docs/REMOTE-CONTROL.md) works with Orchestrator and Agent 0.6.1 without a database migration.

<a name="4openadmin-061"></a>

### 4OpenAdmin 0.6.1 · Automatic recovery and maintenance

- Operators can enable automatic recovery per service and pause it for maintenance. Manual Stop in 4OpenAdmin disables recovery.
- Maps wait for their own World. Repeated failures increase the delay between attempts. The service overview shows why a start is pending.
- Run `--init-db` when upgrading from 0.6.0. Enable [recovery](Tools/4OpenAdmin/docs/REMOTE-CONTROL.md) for each instance and operator role.

<a name="4openadmin-060"></a>

### 4OpenAdmin 0.6.0 · Remote service control

- Start, stop or restart an existing Login, Patch, TLog, World or individual Map container through 4OpenAgent. Review the instance, service, dependencies and known player or connection counts before confirming.
- Each operator sees their own service history for the selected instance. After a lost reply the host reads the recorded result from the agent. An uncertain outcome blocks further changes until verified.
- Back up the control database and agent journals and run `--init-db`. [Remote control](Tools/4OpenAdmin/docs/REMOTE-CONTROL.md) requires explicit permission on the host, agent and operator role.

<a name="4openadmin-056"></a>

### 4OpenAdmin 0.5.6

- Fixed empty flyouts on first open. The Tools menu, tabs and controls now have icons and Czech tooltips. Service and announcement actions explain when a click opens a preview and when it confirms the action.
- [Unified navigation](Tools/4OpenAdmin/docs/DOMAINS.md) shows the path from the signed-in instance across all views. `Alt+Up` opens the parent. Back returns to the previous channel, map, process or filtered service list.
- Selecting a service opens its details directly. If it disappears or its identity changes, the administrator must select a target again.
- The instance shows concurrent problems even after notifications are read. Switching servers keeps alerts for unserved channels in other groups.
- Processes shows connection and process status separately. Map tiles show the map and service numbers. No changes are required to 4OpenOrchestrator 0.5.5, 4OpenAgent 0.5.4 or the database.

<a name="4openadmin-055"></a>

### 4OpenAdmin and 4OpenOrchestrator 0.5.5

- The [instance overview](Tools/4OpenAdmin/docs/DOMAINS.md) shows players, game servers and shared services. Player totals require a fresh report from each visible World.
- Open a channel, game map or service from a server. The navigation arrows restore the previous selection. Press `Alt+Home` to return to the instance.
- **Infrastructure** shows performance, service processes, storage and network traffic. Expired readings disappear from the live display.
- The V2 console adds `overview` and `infrastructure` alongside `instance`. Keep 4OpenAgent 0.5.4 and the existing database schema.

<a name="4openadmin-054"></a>

### 4OpenAdmin, 4OpenOrchestrator and 4OpenAgent 0.5.4

- Selected instances now show permitted Worlds even when the operator cannot manage processes. Group visibility follows permission changes during the session.
- Use `GetInstanceAsync()` or the V2 console command `instance` to read [instance infrastructure](Tools/4OpenAdmin/docs/INFRASTRUCTURE.md), including versions, service inventory, CPU, memory, data volume and network statistics.
- Infrastructure measurements require an updated Agent and Orchestrator. Older agents continue to report service status. No schema migration is required.

<a name="4openadmin-053"></a>

### 4OpenAdmin and 4OpenOrchestrator 0.5.3

- The new [server overview](Tools/4OpenAdmin/docs/HERNI-SERVER.md) shows session player history, channel occupancy, map assignments and service health. The management menu opens existing modules.
- A channel warning opens the affected channel directly. It requires a complete, current list of map registrations with channel data from World.
- Update World, enable `Control:ReportMapChannels` and configure database connections for each instance. The existing management schema and 0.5.2 agent remain compatible.

<a name="4openadmin-052"></a>

### 4OpenAdmin, 4OpenOrchestrator and 4OpenAgent 0.5.2

- Monitor Login, Patch, TLog, World and each Map in the selected instance. The service list separates container state from CT responses. The Instance page also shows World registration and player counts when a fresh report is available.
- A failed container read leaves that service unmeasured. The host checks service IDs, addresses, assignment revision and freshness, then limits updates to authorized groups.
- Upgrade the host, read-only observer, agent and desktop. Enable `CONTROL_OBSERVE_SERVICES=1` on the observer and [configure service names and CT routes](Tools/4OpenAdmin/docs/INSTANCES.md). The 0.5.1 database schema is unchanged. Manual checks remain specific to Patch. Remote process changes are disabled.

<a name="4openadmin-051"></a>

### 4OpenAdmin, 4OpenOrchestrator and 4OpenAgent 0.5.1

- Each [instance](Tools/4OpenAdmin/docs/INSTANCES.md) has a service inventory for Login, Patch, TLog, World and Map. Service IDs survive restarts and renames. Each Map references its group’s World.
- Switch between registered services and check history within the Instance view. Only Patch has live remote process monitoring. Other entries show registration only.
- Version 0.5.1 agents and hosts verify the assignment, inventory revision and service ID in reports. Stop the host, back up the control database, configuration and journals and run `--init-db` before starting the updated host.

<a name="4openadmin-050"></a>

### 4OpenAdmin, 4OpenOrchestrator and 4OpenAgent 0.5.0

- When the profile lists instances, the desktop shows **Instance** above the username. Otherwise the server offers authorized instances after authentication in the same window. The client opens a single available choice automatically.
- The same operator can monitor different instances in separate windows. Each session has its own view and check history. Reconnection preserves the selected instance.
- [Multi-instance mode](Tools/4OpenAdmin/docs/INSTANCES.md) supports monitoring and one-time remote Patch checks. Existing configurations without the agent list remain valid. A complete 0.4.3 database needs no migration.

<a name="4openadmin-043"></a>

### 4OpenAdmin, 4OpenOrchestrator and 4OpenAgent 0.4.3

- The local `--rotate-agent OLD_SHA256 NEW_SHA256` command verifies the old certificate fingerprint and retains the known journal identity. Pending checks block planned rotation. Emergency revocation with `--revoke-agent` remains available.
- The worker reloads its PFX on reconnect. When the original journal becomes accessible after startup failure, the worker opens a new session automatically.
- If agents are enabled, back up the control database and run `--init-db` before starting the new host. The [agent guide](Servers/4OpenAgent/README.md) covers rotation and a repeatable Docker recovery test.

<a name="4openadmin-042"></a>

### 4OpenAdmin, 4OpenOrchestrator and 4OpenAgent 0.4.2

- Open **Uzly** from the Avalonia sidebar or remote Patch details to see the agent version, connection, process, last report and journal readability.
- **Ověřit Patch** records a single observation. Browse the latest 20 checks or find older results by operation ID. After a lost reply the desktop looks up the original request.
- Separate [permissions](Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) govern history and new checks. The pilot observes one remote Patch process. Remote process control remains disabled. The 0.4.1 database schema is unchanged.

<a name="4openadmin-041"></a>

### 4OpenAdmin, 4OpenOrchestrator and 4OpenAgent 0.4.1

- A local administrator can request a one-time observation of the remote Patch process with `--probe-agent OPERATION_ID` and look up its result with `--agent-result OPERATION_ID`.
- The agent records the start and result in SQLite. After a lost reply the host requests the original result. A missing or unfinished step remains unknown. Remote start, stop and restart remain disabled.
- For installations with an agent, back up the control database, run `--init-db` and provide persistent storage for the journal. See the [4OpenAgent guide](Servers/4OpenAgent/README.md).

<a name="4openadmin-040"></a>

### 4OpenAdmin and 4OpenOrchestrator 0.4.0

- Confirmed operations reserve their targets across manual commands and AutoStart. A local World stop covers managed group members. Container changes share one Docker helper.
- Step IDs link an accepted plan to its results. An interrupted operation that started without a confirmed result remains `Unknown`. The host prevents replay and Avalonia explains when an administrator must check the service and release the reservation.
- Drain the queue, stop the host, back up the control database and run `--init-db` even for local installations. See the [upgrade and recovery guide](Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md). The API remains v2 and the remote Patch pilot remains read-only.

<a name="4openadmin-033"></a>

### 4OpenAdmin and 4OpenOrchestrator 0.3.3

- Service previews use a detached snapshot. The host rechecks each target and the impact on players or connected clients at confirmation and immediately before execution.
- The local driver reads process status and identity under one lock. Stopping a local World still covers its managed group members. A Docker World stop affects only the selected container.
- Deploy the complete [host package](Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) including `FourOpen.Orchestrator.Planning.dll`. The database, v2 API and agent protocol are unchanged.

<a name="4openadmin-032"></a>

### 4OpenAdmin and 4OpenOrchestrator 0.3.2

- Service monitoring continues while SQL or an operator connection is slow. The host checks access before publishing each batch.
- Missing service or settings changes trigger a full snapshot. Skipped telemetry samples alone do not.
- The desktop checks supported actions again during confirmation and matches remote Patch reports to the assigned node.
- The upgrade from 0.3.1 keeps the existing database and profiles. See the [deployment notes](Tools/4OpenAdmin/docs/README.md).

<a name="4openadmin-031"></a>

### 4OpenAdmin and 4OpenOrchestrator 0.3.1

- The optional [4OpenAgent pilot](Servers/4OpenAgent/README.md) observes one remote Patch instance over mutual TLS. It is disabled by default and supports observation only.
- The service view distinguishes an offline agent, missing process data and missing Patch responses. You can search by node name.
- Diagnostics now measure request latency including audit and queue times. A failed supplementary audit preserves the receipt of a committed service action.

<a name="4openadmin-030"></a>

### 4OpenAdmin and 4OpenOrchestrator 0.3.0

- TControl is now **4OpenOrchestrator**. The desktop shows Orchestrator in service status, diagnostics and notifications.
- [Update the host](Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) and any custom launch commands to use `FourOpen.Orchestrator.Host.dll`. Rebuild .NET clients with the new `FourOpen.Orchestrator.*` references.
- Upgrading from preview.13 keeps existing profiles, certificates, MFA keys, database schema and network protocols. Reuse the same configuration and state directories.

<a name="4openadmin-024"></a>

### 4OpenAdmin 0.2.4 and TControl preview.13 · Global services

- The 4open Docker profile supports starting, stopping and restarting Login, Patch and TLog. Global services appear separately from each game world's services. TControl displays its version and start time.
- Login and Patch report client connections. The first connection to an empty service or a missing count requires a new stop or restart preview.
- The new TLog collects operational UDP messages and reports accepted and rejected counts. The legacy SQL archive remains separate.
- On Linux, TControl records a recovered process as stopped even when its exit code is unavailable.
- Run the local configuration script again with -Admin and rebuild the control helper. Service group 0 governs access to shared services. [Upgrade instructions](Tools/4OpenAdmin/docs/README.md)

<a name="4openadmin-023"></a>

### 4OpenAdmin 0.2.3 and TControl preview.12 · Map registrations in World

- The Dependencies tab for World shows individual Maps, main character counts and measurement times. The Map view shows its registration within the same group.
- When a responding Map is absent from a current World report, the service overview and notification bell highlight the missing registration. Configure the target explicitly for groups with multiple Worlds.
- The UI distinguishes zero players, missing registrations and unavailable evidence. A lost report leaves the incident open.
- Update TWorld.Server and TControl.Host for individual registrations. Older deployments retain aggregate monitoring. No database migration or Map update is required.

<a name="4openadmin-022"></a>

### 4OpenAdmin 0.2.2 and TControl preview.11 · Service reliability

- Outages take priority over a failed restart setting save. Service details show concurrent issues. The action counter counts each service once. Open individual alerts in the notification center to track their resolution.
- Stop and restart previews update player counts as measurements arrive. If players join an empty service or a known count becomes unavailable, refresh the preview and confirm the new plan separately. TControl checks the same rule before execution.
- When World and Map counts disagree, open the comparison to see each service's count and measurement time.
- The operator list refreshes automatically after reconnection while the security page is open. Changes remain disabled until the list is current. Item search results from an earlier connection stay marked until you search again.

Upgrade TControl.Host to preview.11 first for server-side enforcement. Upgrading from preview.10 requires no database migration.

### 4OpenAdmin 0.2.1 · Sign-in form

The theme switch is centered above the form. The sign-in prompt now asks for a username and password.

### 4OpenAdmin 0.2.0 · Sign-in and account recovery

Sign-in and recovery now share a responsive layout with light and dark themes, the original 4Open logo and a server availability indicator. A progress indicator shows each step of a password reset. If you lose access to your authenticator, you can start recovery directly from the verification screen.

### 4OpenAdmin 0.1.20 and TControl preview.10 · Operator security

The sign-in window now supports password resets and second-factor recovery. Use Security to verify an email address, set up TOTP and save ten backup codes. Administrators can review sessions, revoke access, approve recovery requests and adjust temporary lockout rules.

After a World restart, Map registers connected characters again. After a Map restart, the updated TClient uses a single-use token to try to return players to the game automatically. 4OpenAdmin warns when the player count on World consistently differs from the total across Maps.

In the local Docker setup, open the World or Map service details to start, stop or restart its container. Review the target and impact on players before confirming. The Operations page shows the result. Controls are disabled when the container state cannot be verified.

The Diagnostics tab shows a 30-minute latency chart, outage history and token renewal status, with a JSON export. The client checks the connection after inactivity and network changes. Use “Připojit ihned” to skip the wait before the next retry.

4OpenAdmin now reconnects to TControl automatically in the background. Until fresh data arrives, it shows the last known state and disables actions. It never resends commands. If your credentials expire, sign in again.

Item lookup by ID now works in catalogs containing unnamed items. Looking up an unnamed item directly displays “Bez názvu”. The Dependencies tab shows the number of registered connections reported by World and the measurement time. Check the World log to verify a specific Map registration.

During a monitoring outage, the list keeps the last selection even when searching by alert text. Filters run again on fresh data after reconnection. With the updated TControl host, the desktop offers actions only in permitted groups. Other groups remain visible for monitoring.

Press Enter on a service to open its details and focus the close button. Escape returns focus to the same service even if the list order changes. The [local Docker setup for 4OpenAdmin](Tools/4OpenAdmin/docs/README.md#místní-docker-pro-4openadmin-ve-windows) runs TControl.Host over HTTPS and shows only the configured World and Map instances.

<a name="4openadmin-0110"></a>

### 4OpenAdmin 0.1.10 · Service overview

[4OpenAdmin development guide](Tools/4OpenAdmin/docs/README.md) · [Interface examples](Tools/4OpenAdmin/src/4OpenAdmin.Avalonia/STYLE.md#kontrola-vzhledu) (Czech)

- Select a counter to see all services, healthy services, outages or issues requiring attention. Live counts disappear when TControl monitoring goes offline.
- Each row shows one operational state and a short explanation of any issue. The priority banner offers the next step even for services outside the filter. Repairing a setting that has already been saved cannot toggle automatic restart.
- The topology shows dependencies and affected services. Arrows browse services and page through longer lists of connections. Opening a node sends no service command.
- The detail separates overview, performance, dependencies and history. History retains up to 30 observed changes in the current session. Operations still provides the action log.

<a name="4openadmin-019"></a>

### 4OpenAdmin 0.1.9 and TControl preview.9 · Service dependencies

- The service overview shows each issue and its next step. The highest-priority issue stays visible above filtered results. Confirming an action keeps its progress and outcome on the same page.
- The topology view explains why a service would wait and lists affected services. Conditions run in simulation only. AutoStart and confirmed actions keep their existing behavior.
- TControl checks startup order, cycles, conflicts, dependency health and World restart settings. Map registration with World remains unverified. Upgrading from preview.8 requires no database changes.
- The performance tab charts players, sessions and latency over 5, 15 or 60 minutes within the current session. Gaps mark missing measurements. Services can also be grouped by host.

<a name="4openadmin-018"></a>

### 4OpenAdmin 0.1.8 · Notifications

- The bell counts unread messages. Active incidents stay visible after reading. Entries open the affected service or the operator’s own operation details.
- One shared alert covers monitoring outages. Two distinct replies confirm service recovery. Browsing history does not generate new alerts.
- Active incidents and the latest 100 closed entries remain in memory until sign-out. Events between snapshots or outside a session may be missed. TControl remains at preview.8.

<a name="4openadmin-017"></a>

### 4OpenAdmin 0.1.7 · Avalonia interface

- Sort services by column and group them by group, type or status. Service details show the last measurement alongside the list. Narrow windows switch between the two views.
- Action previews separate process changes from automatic restart changes for each service. History distinguishes recorded results from current state. Expand audit entries for original codes and IDs.
- Items and announcements now have independent group selectors. The message editor identifies unsupported characters before preview.

<a name="4openadmin-016"></a>

### 4OpenAdmin 0.1.6 · TControl.Host 2.0.0-preview.8

- **My actions.** Operators can find their service actions from another workstation, including World stops that affected a group member. The detail view separates the confirmed plan, recorded steps, persisted restart settings and current status. Repairs require a fresh preview and confirmation.
- **Connection recovery.** After a lost reply the client checks the saved operation ID without resending the command. A locally unverified result is distinct from an unknown server outcome.
- **Audit.** Operators with `audit.read` can search by time, operator, operation, action and outcome. `Handled` confirms request processing. Service outcomes are recorded separately. The console adds `history`, `audit-search` and `more`.

**Upgrading from preview.7.** Drain the queue, stop the host, back up the control database, process state and keys, then run `dotnet TControl.Host.dll --init-db`. The migration indexes earlier plans and audit events. The game database is unchanged. [Host instructions](Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md)

<a name="4openadmin-015"></a>

### 4OpenAdmin 0.1.5 · TControl.Host 2.0.0-preview.7

The [4OpenAdmin desktop app](Tools/4OpenAdmin/DISCOVERY.md) uses a trusted profile to find the server. Operators sign in directly in Avalonia, including the second factor when enabled. One personal session covers monitoring and all actions the operator has permission to perform.

- **Live monitoring.** Filter services by group, type or status. Separate indicators show whether the process is running, the connection is open and the service is responding. If TControl stops sending fresh data, the last snapshot stays visible and the app blocks changes.
- **Service actions.** Start or stop a process, reconnect a service, change its automatic restart policy or toggle AutoStart for the whole environment. The preview lists affected services and expires after 30 seconds. TControl checks the target again before acting. After a reconnect, the app waits for a fresh reply on the new connection.
- **Operation history.** If the reply is lost, the app looks up the original operation ID, even after the operator signs in again. It never resends the command automatically. A `Partial` result identifies which restart settings failed to save so the operator can retry just those writes.

**Stopping World disables automatic restarts for every managed service in its group.** Other processes can keep running. Starting World again only restores its own restart policy. Re-enable the others individually as needed.

**Upgrading from preview.6.** Let queued operations finish, stop the old host and back up the control database, process state and keys. Run `dotnet TControl.Host.dll --init-db` with the new host and the existing control database connection. This adds `ServiceActionReports` to SQLite or SQL Server. The game database is unchanged. Follow the [host upgrade guide](Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) before updating the desktop and console. The client library and console are both at version 0.2.0-preview.7. With preview.6, the new desktop can monitor services but cannot control them.

**Verification.** 266 tests passed on Linux, including SQLite and SQL Server tests. The Windows builds and the live game topology in `TGlobal_gsp` still need runtime verification.

<a name="notes-limits"></a>

## Known limitations

- Switching windows can still cause brief stalls in version 4.7.6. During the first and last intervals of the two-minute comparison, three waits exceeded 16.67 ms after focus changes. The longest lasted 39.02 ms. Further window switching after the comparison produced one wait of 71.73 ms.
- The 4.7.3 run did not cover riding. Diagnostics also recorded models without a valid animation or skeleton binding. The counter includes environmental objects, so the count alone cannot establish whether a defect was visible on screen.
- Water reflections use what is visible on screen. Only loaded static objects can cast additional shadows from outside the camera view, and only in the near shadow map.
- Some Gor content, including selected missions and Moray's defense, is reconstructed. Full parity with the reference version and all playthroughs after a server restart remain unverified.

<a name="notes-history"></a>

## Change history

| Date | Main changes | Commits |
|---|---|---|
| Oct 25 | Game services, account access, builds, Happy and Docker | `683e693` `b7c7fe4` `615043f` `f2f16c7` `5df304a` `6d4b4ef` `a240057` |
| Oct 28 | Reference data, tools and restored content | `c68249f` `308c693` `2e68277` |
| Oct 28 | Characters, quests, movement, Czech interface and display settings | `61006ef` `84018c5` `070673a` `706a8ad` `19feb56` `e2c69c2` |
| Oct 28 | Game rules, channels, skill 201 and deployment verification | `949d26c` `7ec3c81` `4eb9a14` |
| Nov 2–3 | Saving, mail, Gor, client data and server recovery | `9f57407` `f469317` `2f4783c` `fa7ef82` `5bac62a` |
| Dec 13 | SDL3 and bgfx, graphics versions 4.6 through 4.7.2, x64 migration and teleports | `80e32ed` `4139660` |
| Dec 13 | GRAFIKA 4.7.3, map loading and navigation | `00a7c92` |
| Dec 13 | GRAFIKA 4.7.4 through 4.7.6, GPU synchronization and frame pacing benchmarks | `e60d7de` |
| Dec 13 | GRAFIKA 4.8 through 4.8.2, graphics profiles and interface settings | `1106335` |
| Dec 13 | Czech and English guides, 4.8.2 release notes and community goal | `e319855` `f8e4633` |
| Dec 14 | Windows client cleanup and package verification | `8fa6819` |
| Dec 14 | GRAFIKA 4.9 through 4.12, terrain, water, shadows, SMAA, resolution changes and character lighting | `fc78981` |
| Dec 15 | 4OpenAdmin 0.1.3–0.1.5 and TControl v2 preview.5–preview.7, sign-in, migration coverage, monitoring and service actions | `4bb3f13` `f9dc81b` `9b27db6` |

Supporting documentation includes the [x64 client audit](Client/X64-AUDIT.md), [graphics benchmark guide](Client/BUILD-CMAKE.md), [Gor quest audit](Gameforge/gor-full-audit.json), [game content restoration status](Gameforge/baseline-readiness.json) and [installation guide](INSTALLATION.en.md).
