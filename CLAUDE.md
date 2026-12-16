# CLAUDE.md

Instructions permanentes pour Claude Code sur ce dépôt. À lire en entier au début de chaque session.

**Lecture au démarrage d'une session (économie de contexte)** : ce fichier, la note de mémoire d'avancement, la ligne de la sous-étape en cours dans `docs/ROADMAP.md`, la spécification de sa phase, puis **uniquement** les documents de référence qu'elle touche. Ne pas relire tout `docs/` à chaque session.

## Le projet en une phrase

**BackupHub** est une plateforme de sauvegarde auto-hébergée, open source (MIT) et **en marque blanche** : un **serveur central** (UI web + API) pilote des **agents** installés sur des machines Linux et Windows 11, qui sauvegardent fichiers et **bases de données** vers **Google Drive** en s'appuyant sur **Restic** (moteur) et **rclone** (transport). Agents disponibles pour **Linux et Windows 11** (avec client de barre des tâches sous Windows) ; **macOS, Android et iOS** (phases 11 à 13) sont prévus, rien n'est encore développé. L'interface est accessible directement sur `http(s)://<IP>:<port>` ; un reverse proxy est optionnel.

Modèle de déploiement : **une instance = un propriétaire** (ADR-0009). Chaque installation porte sa propre marque ; le modèle de données est multi-tenant (ADR-0014) mais la v1 n'expose qu'un tenant.

## Documents de référence

| Fichier | Contenu |
|---|---|
| `docs/ARCHITECTURE.md` | Composants, flux, choix structurants |
| `docs/SECURITY.md` | Modèle de menace et règles de sécurité **non négociables** |
| `docs/PROTOCOL.md` | Contrat gRPC serveur <-> agent |
| `docs/DATA-MODEL.md` | Entités, relations, états |
| `docs/UI.md` | Pages, parcours, direction visuelle |
| `docs/DESIGN-SYSTEM.md` | Tokens, composants, animations |
| `docs/design/dashboard-reference.html` | Maquette de référence du tableau de bord (à ouvrir dans un navigateur) |
| `docs/DEPLOYMENT.md` | Docker Compose serveur, installation des agents |
| `docs/INSTALLATION.md` | Guide d'installation rapide (serveur, Linux, hôtes Docker, Windows) |
| `docs/OPERATIONS.md` | Exploitation : mises à jour, sauvegarde du serveur, rotations, pertes du serveur ou d'un agent |
| `docs/RESTORE-MANUAL.md` | Restauration sans BackupHub |
| `docs/BRANDING-GUIDE.md` | Produire sa propre marque de bout en bout |
| `docs/FEATURES.md` | Catalogue des fonctionnalités retenues et phase cible |
| `docs/DATABASES.md` | Sauvegarde et restauration des bases de données |
| `docs/NOTIFICATIONS.md` | Canaux, règles, format du webhook, file d'envoi |
| `docs/WHITE-LABEL.md` | Marque blanche : ce qui est personnalisable et comment |
| `docs/WINDOWS-CLIENT.md` | Client Windows de barre des tâches et installeur |
| `docs/MACOS-CLIENT.md` | Agent et client de barre de menus macOS |
| `docs/MOBILE-CLIENTS.md` | Applications Android et iOS |
| `docs/ROADMAP.md` | Phases et critères de fin |
| `docs/phases/PHASE-XX-*.md` | Spécification détaillée de chaque phase |
| `docs/adr/` | Décisions d'architecture (ADR) |

En cas de conflit : `SECURITY.md` > ADR > `ARCHITECTURE.md` > spécification de phase > ce fichier. Signale le conflit au lieu de trancher seul.

## Stack technique (voir ADR)

- **Serveur** : .NET 10, ASP.NET Core, EF Core, PostgreSQL, gRPC (canal agents), ASP.NET Core Identity (auth UI).
- **Front** : React + TypeScript + Vite, Tailwind CSS, shadcn/ui, lucide-react, TanStack Query, Recharts, framer-motion. Servi en statique par le serveur. Design : `docs/DESIGN-SYSTEM.md` et maquette `docs/design/dashboard-reference.html`, à respecter fidèlement.
- **Agent** : .NET 10, application console publiée en self-contained single-file, exécutée en service systemd (Linux) ou service Windows.
- **Client de bureau** (Windows livré, macOS en phase 11) : application de barre des tâches/menus **Avalonia** (.NET 10), dialogue avec l'agent local par named pipe (Windows) ou socket Unix (macOS) ; installeurs MSI (WiX) et `.pkg`.
- **Clients mobiles** (phases 12 et 13, non développés) : **.NET MAUI** (Android + iOS), synchronisation par réveils (pas de connexion permanente), distribution hors store.
- **i18n** : react-i18next côté front, ressources JSON côté serveur (e-mails, notifications). Français par défaut, anglais fourni.
- **Modèles d'e-mails** : Fluid (syntaxe Liquid, rendu sans exécution de code).
- **Moteur** : binaires `restic` et `rclone` pilotés par l'agent (jamais réimplémentés).
- **Tests** : xUnit v3 (Microsoft Testing Platform), AwesomeAssertions (fork Apache-2.0 de FluentAssertions, dont la v8 est sous licence commerciale : ne pas l'utiliser), Testcontainers (PostgreSQL), Vitest + Testing Library côté front, Playwright pour l'E2E.
- **CI** : GitHub Actions, build + tests + scan Trivy des images.

## Structure cible du dépôt

```
/src
  /BackupHub.Server            ASP.NET Core : API REST, gRPC, hébergement du front
  /BackupHub.Application       Cas d'usage, interfaces, DTO
  /BackupHub.Domain            Entités, règles métier, sans dépendance technique
  /BackupHub.Infrastructure    EF Core, CA interne, chiffrement des secrets, planification
  /BackupHub.Contracts         Fichiers .proto partagés serveur/agent
  /BackupHub.Agent             Service agent (Linux + Windows)
  /BackupHub.Agent.Ipc         Contrat named pipe agent <-> client Windows
  /BackupHub.Tray              Client de bureau Avalonia (Windows ; macOS en phase 11)
  /BackupHub.Mobile            Application .NET MAUI (phases 12 et 13, pas encore créé)
  /web                         Front React
/branding
  /default                     Marque par défaut (BackupHub) : brand.json, agent-brand.json, logos, icônes
  /demo                        Marque fictive de démonstration (docs/BRANDING-GUIDE.md)
/build                         Cibles MSBuild de la marque des agents, licences
/installer
  /windows                     Projet WiX (MSI : service agent + client tray)
  /macos                       Scripts pkgbuild/productbuild (phase 11, pas encore créé)
/spikes                        Prototypes de la phase 00
/tests
  /BackupHub.Domain.Tests
  /BackupHub.Application.Tests
  /BackupHub.Server.IntegrationTests
  /BackupHub.Agent.Tests
  /BackupHub.Tray.Tests
/deploy
  docker-compose.yml, Dockerfile.server, smoke-test.sh
  /agent                       Paquets et scripts d'installation des agents, signature
  /release                     Notes de version
/docs
```

## Conventions

- **Langue** : code, identifiants et commentaires en anglais. Commits, titres et descriptions de PR en français. Documentation dans `docs/` en français.
- **Typographie de la doc** : ne jamais utiliser de tiret cadratin.
- **C#** : nullable activé, `TreatWarningsAsErrors`, analyzers .NET activés, `async` de bout en bout, `CancellationToken` propagé partout.
- **Front** : TypeScript strict, pas de `any`, composants fonctionnels, appels API uniquement via TanStack Query.
- **Configuration** : options typées (`IOptions<T>`) validées au démarrage (`ValidateOnStart`).
- **Logs** : structurés (Serilog ou logging natif en JSON). **Jamais de secret dans un log**, y compris en Debug.
- **Dépendances** : **aucun nouveau paquet (NuGet, npm, outil, image) sans accord explicite**, demandé dans le plan avec sa justification et sa licence. Licences compatibles MIT uniquement (MIT, BSD, Apache-2.0, MS-PL...). Pas de GPL/AGPL dans les binaires distribués.

## Règles marque blanche (voir `docs/WHITE-LABEL.md`)

- **Aucun nom de produit, logo ou couleur de marque codé en dur** dans un texte visible : UI, e-mails, notifications, scripts d'installation, noms de service, client Windows. Tout passe par la configuration de marque (`IBrandProvider` côté serveur, `useBrand()` côté front, fichier de marque à la construction pour l'agent et le client Windows).
- Le nom `BackupHub` reste autorisé dans le **code** (namespaces, projets), invisible pour l'utilisateur final.
- **Aucun texte visible en dur** : clés i18n uniquement, dans les deux langues.
- Couleurs et polices uniquement via les design tokens (variables CSS), jamais de couleur hexadécimale dans un composant.
- Aucune dépendance à une infrastructure particulière : domaines, ports, chemins, proxys toujours configurables.

## Règles de sécurité à respecter en permanence

Résumé de `docs/SECURITY.md`, à relire avant toute modification touchant l'agent, l'auth ou les secrets :

1. L'agent **n'exécute jamais de commande arbitraire** reçue du serveur. Jeu de commandes fermé défini dans `PROTOCOL.md`.
2. Les **racines navigables et les hooks** sont définis **localement** dans la configuration de l'agent. Le serveur ne peut ni les élargir ni les modifier.
3. Le navigateur de fichiers est **en lecture des métadonnées uniquement** (nom, type, taille, date). Jamais le contenu.
4. Toute connexion agent -> serveur est en **mTLS** après enrôlement. L'enrôlement utilise un jeton à usage unique et à durée limitée.
5. L'accès à l'UI exige **mot de passe + second facteur** (TOTP obligatoire, passkey/WebAuthn en option). Aucun contournement, y compris en développement (utiliser un utilisateur de dev avec TOTP connu).
6. Les secrets (tokens OAuth Google, mots de passe Restic) sont **chiffrés au repos** et ne transitent vers l'agent qu'au moment de l'exécution.
7. Toute action sensible est **journalisée** dans l'audit log.
8. Les données sauvegardées **ne transitent jamais par le serveur central**.
9. Toute donnée d'un tenant porte `TenantId` et est **isolée par un filtre global** ; le tenant vient de la session ou du certificat de l'agent, jamais de la requête (`SECURITY.md` S19).
10. Les commandes de dump de bases sont **construites par l'agent** à partir d'un jeu fermé de moteurs et de paramètres validés ; l'intégration Docker (découverte, arrêt de stack) est **désactivée par défaut** et activée localement dans `agent.json`.
11. Toute mise à jour d'agent est un **paquet signé**, vérifié par l'agent avant installation.

Si une demande contredit l'une de ces règles, arrête-toi et explique pourquoi avant d'écrire du code.

## Méthode de travail

1. **Étape = sous-étape** (`01a`, `01b`...) du découpage de `docs/ROADMAP.md`, commencée seulement après validation de la précédente. Lire la spécification de la phase avant de commencer. **3 fonctionnalités au plus par sous-étape**, regroupées par code touché ; une sous-étape = une session = une PR. Si une sous-étape s'avère plus grosse que prévu, proposer de la redécouper avant de coder.
2. **Avant de coder** : plan court (fichiers créés ou modifiés, tests prévus, paquets demandés) et **attendre l'accord**.
3. **Tests d'abord pour le domaine et le protocole**. Chaque critère d'acceptation de la phase doit être couvert par un test automatisé ou une vérification manuelle documentée.
4. **Petits incréments** : commits atomiques, build vert à chaque commit. **Pas de refactor hors du périmètre de l'étape.**
5. **Fin d'étape** : `dotnet build`, `dotnet test`, `dotnet format --verify-no-changes`, `npm run lint`, `npm test`, `npm run build` verts ; critères cochés dans le fichier de phase ; `docs/` mis à jour si une décision a évolué (nouvel ADR si besoin) ; résumé **fait / reste** ; **récapitulatif de consommation** (voir ci-dessous).
6. **Ne pas anticiper** les phases suivantes au-delà de ce qui est nécessaire (pas d'abstraction spéculative).
7. **Informations manquantes** : poser la question plutôt qu'inventer un comportement, un port, un chemin ou un paramètre d'infrastructure.
8. **Licence ou API non conforme à la spec** : le signaler, ne pas le contourner.
9. **Changement à risque** (droits, exposition réseau, suppression de données) : l'annoncer en une ligne en tête de réponse et attendre l'accord avant de l'appliquer.
10. **Fin du workflow d'une étape** (PR fusionnée, tag éventuel posé) : s'arrêter, faire le bilan, **recommander le modèle** pour l'étape suivante avec sa justification (le plus économique pour le front, le CRUD, le packaging et la doc ; le plus capable pour la sécurité, la cryptographie, le protocole et les bugs difficiles), puis donner le prompt de l'étape suivante.
11. **Récapitulatif de consommation** en fin d'étape : durée de la session, tokens (entrée, sortie, lecture et écriture de cache), coût équivalent API et taille du contexte, lus via `get_session` ; demander à l'utilisateur le pourcentage de quota affiché. Budget cible : **10 % du quota hebdomadaire par jour**. Le suivi est conservé dans la mémoire Claude Code du dépôt, **jamais dans un fichier du dépôt**.
12. **Continuité** : en fin de session, mettre à jour la note de mémoire d'avancement (sous-étape, branche, PR, décisions prises, prochaine action) pour qu'une nouvelle session reparte sans relire tout le projet.

## Git et pull requests

- **Branches** : `feature/etape-Nx-sujet` pour une sous-étape (ex. `feature/etape-01a-auth-serveur`), `feature/sujet`, `fix/sujet` ou `docs/sujet` sinon. Une branche par sujet, **jamais réutilisée** après fusion.
- **Commits** : Conventional Commits, message en français (`feat: ajoute l'enrôlement TOTP`, `fix: ...`, `docs: ...`, `test: ...`, `refactor: ...`, `chore: ...`, `ci: ...`, `security: ...`).
- **Aucun identifiant de modèle d'IA** dans les commits, les PR ou les fichiers : pas de ligne `Co-Authored-By` d'IA, pas de mention d'assistant ou de session.
- **Pull requests** : Claude ouvre les PR lui-même vers `main`, avec un titre au format Conventional Commits et une description en français (contexte, changements, tests, reste à faire).
- **Fusion** : Claude fusionne lui-même (squash) **dès que toutes les vérifications GitHub de la PR sont vertes**. Une vérification rouge ou en attente bloque la fusion ; jamais de contournement (pas de test désactivé, pas de fusion forcée).

## Versions et publication

- **SemVer**, tag annoté `vX.Y.Z` posé sur `main` **après fusion et CI verte** de `main`. Le push du tag publie l'image serveur sur GHCR (workflow `release.yml`).
- **Phase N terminée** (dernière sous-étape fusionnée) : `v0.N.0` jusqu'à la phase 09 ; la phase 10 se termine par `v1.0.0`. Sous-étape intermédiaire fusionnée : pas de tag.
- **Correctif fusionné** (`fix/`) touchant l'application : version de correctif (`v0.N.1`, `v0.N.2`...).
- **Docs ou CI seules** : pas de tag.
- **`v1.0.0`** quand les phases 00 à 10 sont terminées et validées. Ensuite : étape = version mineure ; rupture (migration irréversible, variable de configuration supprimée ou renommée) = version majeure.
- Le tag fait partie du workflow : en fin d'étape ou de correctif fusionné, le poser sans attendre.

## Commandes utiles

```bash
dotnet build
dotnet test
dotnet run --project src/BackupHub.Server
dotnet run --project src/BackupHub.Agent -- --config ./dev/agent.json
cd src/web && npm install && npm run dev
docker compose -f deploy/docker-compose.yml up -d --build
```

L'agent a besoin d'un `agent.json` de développement (jamais versionné) et d'un enrôlement ; `docker compose` a besoin de `deploy/.env` et de `deploy/secrets/` (`docs/DEPLOYMENT.md`).
