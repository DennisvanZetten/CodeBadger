# CodeBadger 1.0.0.1 — interne Mac-testbuild

**Broncode:** branch `development`  
**Doelgroep:** intern testen op macOS  
**Status:** concept-release notes voor de interne testbuild

Deze notities beschrijven de functionaliteit die in de huidige development-build aanwezig is, met nadruk op gebruik op Mac. Welke onderdelen werken hangt mede af van de lokaal geïnstalleerde tools, agentversies, configuratie en rechten. De Mac Release-configuratie is nog niet end-to-end gevalideerd; zie **Bekende beperkingen op Mac**.

## Wat zit erin

### Repositories en agenten

- Meerdere repositories toevoegen, ordenen, activeren/deactiveren en openen in afzonderlijke tabs of vensters.
- Een projectmap koppelen aan OpenCode, Claude Code, Codex of Hermes. CodeBadger controleert of het gekozen agentcommando beschikbaar is.
- Agentterminals gebruiken vanuit de repositorywerkruimte; OpenCode-sessies kunnen waar ondersteund worden hervat.
- Agentconfiguratie bekijken en beheren, waaronder MCP-servers en projectspecifieke skills voor ondersteunde agenten. CodeBadger maakt bij wijzigingen aan bestaande configuratie eerst een back-up.
- Modellen en agentvoorkeuren instellen voor de CodeBadger-agentervaring.

### CodeBadger-werkruimte

- Een interactieve CodeBadger-composer gebruiken voor prompts, agentantwoorden, toolstatus en sessiebediening.
- Agentwerk volgen met sessietabs, voortgangs-/activiteitsstatus, vragen om invoer of toestemming en meldingen wanneer ondersteund.
- Ideeën, wensen, taken en bugs lokaal bijhouden. Taken kunnen aan een OpenCode-sessie, repository, branch en optioneel ticket worden gekoppeld.
- Een taak starten in een nieuwe OpenCode-sessie met een repository-storytemplate en branchkeuze.
- Een in-app handleiding en applicatielogboek raadplegen.

### Git

- Branches, commits, wijzigingsstatus en diffs bekijken.
- Bestanden stagen/unstagen, wijzigingen beoordelen en commits maken; optioneel een commitbericht met AI genereren.
- Branches maken en wisselen, commits cherry-picken of reverten, geschikte branches mergen en Git-stashes beheren.
- Pullen en pushen met controles op lokale wijzigingen en remote-status.
- Mergeconflicten in een ingebouwde editor oplossen.
- Submodules bekijken en synchroniseren; Git-hostaanmeldingen en authenticatieproblemen beheren/diagnosticeren.

### Configuratie en integraties

- Ticketworkflows configureren met Jira of GitHub Issues via een ingestelde MCP-server.
- Optioneel Slack- of Discord-sessiemeldingen instellen (één actief kanaal tegelijk), met antwoorden vanuit gekoppelde sessiethreads voor ondersteunde agentworkflows.
- AI-modelproviders, API-sleutels, thema, taal, terminalweergave en andere applicatievoorkeuren instellen.

## Bekende beperkingen op Mac

- **CodeBadgers Windows OpenCode-sandbox ontbreekt.** De Windows AppContainer-modi en de SDK-chat/directe bewerking voor grote selecties hebben geen werkende Mac-versie. Op Mac start OpenCode niet via deze geïsoleerde Windows-workflow.
- **De experimentele Mac-sandbox is geen vervanging.** Er is Mac-sandboxcode en er zijn diagnostische/synthetische tests, maar normale Mac-sandboxsessies zijn in een standaardbuild uitgeschakeld. De volledige repository-, agent-, review- en stop/recoverycyclus is nog geen ondersteunde dagelijkse functie.
- **Windows Terminal bulkactie ontbreekt.** De Windows-actie die repositories in Windows Terminal (`wt.exe`) opent heeft geen Mac-equivalent. Op Mac kan een repository afzonderlijk in Terminal.app worden geopend; dit is een gewone externe zsh-terminal, geen geïntegreerd CodeBadger-terminalvenster.
- **Windows-specifieke beheeracties ontbreken.** Windows AppContainer, PowerShell-specifieke acties en Git for Windows-updatefuncties zijn niet beschikbaar als Mac-functies.
- **CodeBadger-app-updates installeren niet automatisch op Mac.** De ingebouwde installer/updater is Windows/MSIX-specifiek; een nieuwe Mac-build moet handmatig worden geïnstalleerd.
- **Meldingen volgen niet elke agent gelijk.** Slack/Discord-sessie-integratie en automatische sessiebewaking zijn afhankelijk van agent en sessietype; de OpenCode-workflow is de primaire ondersteunde route. Controleer dit tijdens het testen met jouw agent.
- **Externe tools zijn lokale vereisten.** Git, `gh`, `az` en gekozen agents moeten geïnstalleerd zijn en vindbaar zijn via `PATH`. CodeBadger voegt gangbare installatiemappen toe, maar voor afwijkende installatielocaties moet de app vanuit een shell met de juiste `PATH` worden gestart.
- **Mac Release-toegang is nog niet gevalideerd.** De lokale Debug-configuratie schakelt Apples App Sandbox uit; de Release-configuratie schakelt die in. De mapkiezer houdt security-scoped toegang in het geheugen van de actieve app bij. Werken met repositories en externe agentprocessen in Release, inclusief toegang na herstart, is nog niet end-to-end bevestigd. Deze interne testnotities zijn daarom geen claim dat een gesandboxte Release-build distributieklaar is.
- **Mac-sandboxdiagnostiek is Apple Silicon-georiënteerd.** De aanwezige Mac-sandboxproeven zijn op ARM64 gericht; behandel Intel-Mac-ondersteuning niet als gevalideerd.

## Testfocus voor deze interne build

1. Repository toevoegen via de Mac-mapkiezer, CodeBadger afsluiten/herstarten en controleren of de repository opnieuw toegankelijk is.
2. Per gebruikte agent controleren: detectie, starten in de repository, prompts/invoer, bestanden lezen en wijzigen, en terminal afsluiten/herstarten.
3. Git-status, diff, stage/commit, branchwissel, pull/push, conflictweergave en submodules testen met een veilige testrepository.
4. De CodeBadger-composer, ideeën/taken, MCP-configuratie, ticketworkflow en eventuele Slack-/Discord-koppeling testen die je gebruikt.
5. De Mac Release-build apart testen voordat die als vervanging voor Debug wordt gebruikt; noteer verschillen in maptoegang, agentstart en gedrag na opnieuw starten.

Rapporteer bij feedback de gebruikte macOS-versie, Mac-architectuur, buildconfiguratie (Debug/Release), agentnaam/-versie en relevante logmeldingen. Deel geen API-sleutels, tokens of vertrouwelijke repository-inhoud in een bugrapport.
