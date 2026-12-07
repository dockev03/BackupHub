# CLAUDE.md

Instructions permanentes pour Claude Code sur ce dépôt. À lire en entier au début de chaque session.

## Le projet en une phrase

**BackupHub** est une plateforme de sauvegarde auto-hébergée, open source (MIT) et **en marque blanche** : un **serveur central** (UI web + API) pilote des **agents** installés sur des machines Linux et Windows 11, qui sauvegardent fichiers et **bases de données** vers **Google Drive** en s'appuyant sur **Restic** (moteur) et **rclone** (transport). Agents disponibles pour **Linux, Windows 11 et macOS** (avec client de barre des tâches / de menus) et pour **Android et iOS** (applications installées hors store). L'interface est accessible directement sur `http(s)://<IP>:<port>` ; un reverse proxy est optionnel.

Modèle de déploiement : **une instance = un propriétaire** (ADR-0009). Chaque installation porte sa propre marque ; pas de multi-tenant en v1.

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
| `docs/FEATURES.md` | Catalogue des fonctionnalités retenues et phase cible |
| `docs/DATABASES.md` | Sauvegarde et restauration des bases de données |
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
- **Client de bureau** (Windows + macOS) : application de barre des tâches/menus **Avalonia** (.NET 10), dialogue avec l'agent local par named pipe (Windows) ou socket Unix (macOS) ; installeurs MSI (WiX) et `.pkg`.
- **Clients mobiles** : **.NET MAUI** (Android + iOS), synchronisation par réveils (pas de connexion permanente), distribution hors store.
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
  /BackupHub.Tray              Client de bureau Avalonia (Windows + macOS)
  /BackupHub.Mobile            Application .NET MAUI (Android + iOS)
  /web                         Front React
/branding
  /default                     Marque par défaut (BackupHub) : brand.json, logos, favicon
/installer
  /windows                     Projet WiX (MSI : service agent + client tray)
  /macos                       Scripts pkgbuild/productbuild, LaunchDaemon, LaunchAgent
/tests
  /BackupHub.Domain.Tests
  /BackupHub.Application.Tests
  /BackupHub.Server.IntegrationTests
  /BackupHub.Agent.Tests
/deploy
  docker-compose.yml, Dockerfile.server, scripts d'installation agent
/docs
```

## Conventions

- **Langue** : code, identifiants, commits et commentaires en anglais. Documentation dans `docs/` en français.
- **Typographie de la doc** : ne jamais utiliser de tiret cadratin.
- **Commits** : Conventional Commits (`feat:`, `fix:`, `docs:`, `test:`, `refactor:`, `chore:`, `security:`).
- **Branches** : noms parlants qui décrivent le contenu, préfixés par le type : `feat/phase-01-totp-enrollment`, `fix/agent-reconnect-backoff`, `docs/adr-0014-...`. Jamais de nom générique ou aléatoire (`dev`, `test2`, `patch-1`...). Une branche = un sujet.
- **C#** : nullable activé, `TreatWarningsAsErrors`, analyzers .NET activés, `async` de bout en bout, `CancellationToken` propagé partout.
- **Front** : TypeScript strict, pas de `any`, composants fonctionnels, appels API uniquement via TanStack Query.
- **Configuration** : options typées (`IOptions<T>`) validées au démarrage (`ValidateOnStart`).
- **Logs** : structurés (Serilog ou logging natif en JSON). **Jamais de secret dans un log**, y compris en Debug.
- **Dépendances** : n'en ajouter une que si elle est justifiée ; le mentionner dans la PR/le résumé de session. Licences compatibles MIT uniquement (MIT, BSD, Apache-2.0, MS-PL...). Pas de GPL/AGPL dans les binaires distribués.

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
9. Les commandes de dump de bases sont **construites par l'agent** à partir d'un jeu fermé de moteurs et de paramètres validés ; l'intégration Docker (découverte, arrêt de stack) est **désactivée par défaut** et activée localement dans `agent.json`.
10. Toute mise à jour d'agent est un **paquet signé**, vérifié par l'agent avant installation.

Si une demande contredit l'une de ces règles, arrête-toi et explique pourquoi avant d'écrire du code.

## Méthode de travail

1. **Une phase à la fois**, dans l'ordre de `docs/ROADMAP.md`. Lire la spécification de la phase avant de commencer.
2. **Planifier avant de coder** : proposer un plan (fichiers créés/modifiés, tests prévus) et attendre validation pour toute phase ou changement transverse.
3. **Tests d'abord pour le domaine et le protocole**. Chaque critère d'acceptation de la phase doit être couvert par un test automatisé ou une vérification manuelle documentée.
4. **Petits incréments** : commits atomiques, build vert à chaque commit.
5. **Fin de phase** : `dotnet build`, `dotnet test`, `npm run build`, `npm test` verts ; cocher les critères dans le fichier de phase ; mettre à jour `docs/` si l'implémentation a fait évoluer une décision (nouvel ADR si besoin).
6. **Ne pas anticiper** les phases suivantes au-delà de ce qui est nécessaire (pas d'abstraction spéculative).
7. **Informations manquantes** : poser la question plutôt qu'inventer un comportement, un port, un chemin ou un paramètre d'infrastructure.

## Commandes utiles

```bash
dotnet build
dotnet test
dotnet run --project src/BackupHub.Server
dotnet run --project src/BackupHub.Agent -- --config ./dev/agent.json
cd src/web && npm install && npm run dev
docker compose -f deploy/docker-compose.yml up -d --build
```

Ces commandes sont la cible ; elles deviennent valides au fil des phases.
