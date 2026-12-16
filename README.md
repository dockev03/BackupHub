# BackupHub

[![CI](https://github.com/dockev03/BackupHub/actions/workflows/ci.yml/badge.svg)](https://github.com/dockev03/BackupHub/actions/workflows/ci.yml) [![Security](https://github.com/dockev03/BackupHub/actions/workflows/security.yml/badge.svg)](https://github.com/dockev03/BackupHub/actions/workflows/security.yml) [![Licence : MIT](https://img.shields.io/badge/licence-MIT-blue.svg)](LICENSE)

> Copyright (c) 2026 GUILLOUD Kévin. Logiciel libre distribué sous licence MIT, voir [LICENSE](LICENSE).

Plateforme de sauvegarde auto-hébergée, centralisée, multi-machines et **en marque blanche**. Open source sous licence MIT.

- Un **serveur central** (image Docker amd64/arm64) : interface web avec double authentification, API, planification, historique, notifications.
- Une interface accessible directement sur `https://<IP>:<port>`, reverse proxy optionnel.
- Des **agents** Linux et Windows 11 qui se connectent au serveur, exposent leur arborescence en lecture et exécutent les sauvegardes, avec un client dans la barre des tâches sous Windows.
- Des sauvegardes **chiffrées, dédupliquées et versionnées** de fichiers **et de bases de données** vers **Google Drive**, grâce à Restic et rclone.
- **Votre marque** : nom, logos, couleurs, textes, e-mails, nom de l'agent et installeur personnalisables.

> Statut : les phases 00 à 10 (serveur, agents Linux et Windows, client Windows) forment la version 1.0. L'agent macOS et les applications Android et iOS (phases 11 à 13) sont prévus mais **pas encore disponibles**, voir `docs/ROADMAP.md`.

## Fonctionnalités de la v1

**Sauvegarde**
- Fichiers et dossiers, avec exclusions, planification cron, rétention, hooks locaux.
- Bases MariaDB, MySQL, PostgreSQL, MongoDB et Redis en flux, sans fichier temporaire ; SQLite par une copie cohérente temporaire. SQL Server est reporté après la v1.
- Découverte automatique des conteneurs de bases et projets Docker Compose ; arrêt temporaire d'une stack pour une sauvegarde cohérente.
- Limitation de bande passante par plages horaires ; fonctionnement hors ligne si le serveur est indisponible.

**Restauration et fiabilité**
- Navigation dans les snapshots, comparaison de deux snapshots, restauration de fichiers ou de bases, y compris vers une autre machine.
- Vérification d'intégrité planifiée et tests de restauration automatiques.
- Protection contre les suppressions (seuil minimal, suppression différée et annulable).

**Supervision**
- Tableau de bord, quotas et espace utilisé, détection d'anomalies (indice de chiffrement massif).
- Alertes e-mail par tâche (échec, succès, retard).
- Notifications : e-mail, webhook, Discord, Slack, Telegram, ntfy, Uptime Kuma, Healthchecks ; rapport hebdomadaire.

**Administration**
- Enrôlement des agents par jeton, mTLS, groupes et étiquettes, modèles de jobs.
- Mises à jour des agents depuis l'interface, par paquets signés.
- Export/import chiffré de la configuration, audit complet.
- Interface FR/EN, assistant de premier démarrage.

## Ce que BackupHub ne fait pas

- Il ne réimplémente pas de format de sauvegarde : un dépôt BackupHub est un dépôt Restic standard, restaurable sans BackupHub.
- Il ne fait pas transiter les données sauvegardées par le serveur central.
- Il n'exécute pas de commandes arbitraires sur les machines.
- Il ne gère pas plusieurs clients isolés sur une même instance (pas de multi-tenant en v1).

## Développement

Prérequis : SDK .NET 10 (voir `global.json`), Node.js 22.

```bash
dotnet build
dotnet test
```

```bash
cd src/web
npm ci
npm run dev
```

`npm run dev` sert l'interface complète ; la page de démonstration du design system est sur `/design`, en développement seulement. La marque du serveur de développement est lue dans `branding/default/` (ou dans le dossier indiqué par la variable `BRAND_DIR`).

Contrôles exécutés par la CI : `npm run lint`, `npm run format:check`, `npm test`, `npm run build`, `npm run licenses`, `dotnet nuget-license` (outil local, `dotnet tool restore`) et un scan Trivy.

## Démarrer avec Claude Code

1. Cloner le dépôt et ouvrir Claude Code à la racine.
2. Claude Code lit automatiquement `CLAUDE.md`.
3. Demander l'étape suivante de `docs/ROADMAP.md` : Claude propose un plan et attend l'accord avant de coder.

## Documentation

| Document | Sujet |
|---|---|
| [CLAUDE.md](CLAUDE.md) | Règles de travail pour Claude Code |
| [docs/FEATURES.md](docs/FEATURES.md) | Fonctionnalités retenues et phase cible |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Architecture générale |
| [docs/SECURITY.md](docs/SECURITY.md) | Modèle de menace, exigences de sécurité |
| [docs/PROTOCOL.md](docs/PROTOCOL.md) | Protocole serveur <-> agent |
| [docs/DATA-MODEL.md](docs/DATA-MODEL.md) | Modèle de données |
| [docs/DATABASES.md](docs/DATABASES.md) | Sauvegarde des bases de données |
| [docs/WHITE-LABEL.md](docs/WHITE-LABEL.md) | Marque blanche |
| [docs/WINDOWS-CLIENT.md](docs/WINDOWS-CLIENT.md) | Client Windows et MSI |
| [docs/MACOS-CLIENT.md](docs/MACOS-CLIENT.md) | Agent et client macOS (prévu) |
| [docs/MOBILE-CLIENTS.md](docs/MOBILE-CLIENTS.md) | Applications Android et iOS (prévu) |
| [docs/UI.md](docs/UI.md) | Interface et direction visuelle |
| [docs/DESIGN-SYSTEM.md](docs/DESIGN-SYSTEM.md) | Design system et maquette de référence |
| [docs/INSTALLATION.md](docs/INSTALLATION.md) | Installation rapide |
| [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) | Déploiement (référence) |
| [docs/OPERATIONS.md](docs/OPERATIONS.md) | Exploitation : mises à jour, sauvegarde du serveur, rotations, pannes |
| [docs/RESTORE-MANUAL.md](docs/RESTORE-MANUAL.md) | Restaurer sans BackupHub |
| [docs/BRANDING-GUIDE.md](docs/BRANDING-GUIDE.md) | Produire sa propre marque |
| [docs/NOTIFICATIONS.md](docs/NOTIFICATIONS.md) | Notifications |
| [docs/ROADMAP.md](docs/ROADMAP.md) | Phases de développement |
| [docs/adr/](docs/adr/) | Décisions d'architecture |

## Licence

[MIT](LICENSE). Restic (BSD-2-Clause) et rclone (MIT) sont redistribués avec les agents sous leurs licences respectives.
