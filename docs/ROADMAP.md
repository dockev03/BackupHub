# Feuille de route

Chaque phase est livrable, testable et se termine par un build vert. Ne pas commencer une phase avant que la précédente ait tous ses critères cochés. Les identifiants de fonctionnalités renvoient à `FEATURES.md`.

| Phase | Objectif | Fonctionnalités | Spécification | Statut |
|---|---|---|---|---|
| 00 | Fondations : solution, CI, spike gRPC mTLS, socle marque et i18n | W01, W02, F46 | [PHASE-00](phases/PHASE-00-FONDATIONS.md) | Terminée |
| 01 | Authentification 2FA, accès direct IP:port, assistant de premier démarrage, squelette UI | W01, W06, NET1 | [PHASE-01](phases/PHASE-01-AUTH-UI.md) | Terminée |
| 02 | Agents : enrôlement, mTLS, connexion, groupes, agent rebrandable multi-arch | W04, W05, F44 | [PHASE-02](phases/PHASE-02-AGENTS.md) | Terminée (`v0.2.0`) |
| 03 | Navigateur de fichiers distant | | [PHASE-03](phases/PHASE-03-NAVIGATEUR.md) | Terminée (`v0.3.0`) |
| 04 | Destination Google Drive, sauvegarde manuelle de fichiers, bande passante | F12 | [PHASE-04](phases/PHASE-04-SAUVEGARDE.md) | Terminée (`v0.4.0`) |
| 05 | Planification, rétention, hooks, hors ligne, tableau de bord, quotas, alertes e-mail par tâche | F13, F36 | [PHASE-05](phases/PHASE-05-PLANIFICATION.md) | Terminée (`v0.5.0`) |
| 06 | Bases de données et intégration Docker | F01, F02, F22, F03, F04, F05 | [PHASE-06](phases/PHASE-06-BASES-DE-DONNEES.md) | Terminée (`v0.6.0`) |
| 07 | Restauration, snapshots, intégrité, protection | F20, F21, F24, F25, F26, F23 | [PHASE-07](phases/PHASE-07-RESTAURATION-INTEGRITE.md) | Terminée (`v0.7.0`) |
| 08 | Notifications, rapports, anomalies | F30, F31, F33, F35, W03 | [PHASE-08](phases/PHASE-08-NOTIFICATIONS.md) | Terminée (`v0.8.0`) |
| 09 | Client Windows de barre des tâches et MSI | WIN | [PHASE-09](phases/PHASE-09-CLIENT-WINDOWS.md) | Terminée (`v0.9.0`) ; vérifications manuelles sur Windows 11 à faire |
| 10 | Administration avancée, mises à jour signées, durcissement, release | F40, F41, F45 | [PHASE-10](phases/PHASE-10-ADMIN-RELEASE.md) | En cours (10d-2 : vérifications réelles, puis `v1.0.0`) |
| 11 | Agent macOS et client de barre de menus | MAC | [PHASE-11](phases/PHASE-11-MACOS.md) | À faire |
| 12 | Application Android | AND | [PHASE-12](phases/PHASE-12-ANDROID.md) | À faire |
| 13 | Application iOS | IOS | [PHASE-13](phases/PHASE-13-IOS.md) | À faire |

## Découpage en sous-étapes

Une sous-étape = une session de travail = une PR, 3 fonctionnalités au plus. Le tag `v0.N.0` est posé à la fusion de la dernière sous-étape de la phase N. Taille : S (moins d'une demi-journée de budget), M (environ une journée), L (une à deux journées).

| Sous-étape | Contenu | Taille | Statut |
|---|---|---|---|
| 01a | Serveur : socle et déploiement (hébergement `/api/v1` et front, EF Core + PostgreSQL, NET1 HTTPS auto-signé, `TrustedProxies`, en-têtes, Dockerfile, compose, `release.yml`) | L | Fait |
| 01b | Serveur : Identity, 2FA TOTP et codes de récupération, politique 2FA globale, lockout, rate limiting, anti-forgery, jeton de setup, audit | L | Fait |
| 01c | Marque (W01) : `IBrandProvider`, `GET /api/v1/branding`, assets `/branding/*`, API d'administration, écran Administration > Marque | M | Fait |
| 01d | Front : client API et session expirée, connexion / TOTP / récupération, layout (1d-1) ; enrôlement TOTP, assistant W06, bandeau HTTP pur (1d-2) ; page Audit et E2E (1d-3) | M | Fait |
| 01e | Préparation multi-tenant (ADR-0014) : entité `Tenant` et tenant par défaut, `TenantId` sur les utilisateurs et l'audit, `ITenantContext`, filtres globaux, tests d'isolation | M | Fait |
| 02a-1 | Serveur : CA interne et certificat du canal agents (port 9443, SAN IP/DNS) ; jetons d'enrôlement (API, audit) ; RPC `Enroll` (signature de CSR, limitation de débit, refus générique) | L | Fait |
| 02a-2 | Agent : hôte générique et `agent.json` validé ; clé privée et CSR, stockage protégé (`0600` Linux, DPAPI machine Windows) ; enrôlement avec vérification de l'empreinte CA avant envoi du jeton | M | Fait |
| 02b-1a | Serveur : `AgentGateway` mTLS (chaîne vers la CA, révocation en base, identité et tenant issus du certificat) ; `Connect` (`Hello`, `Heartbeat`, `Welcome`) et registre à flux unique | M | Fait |
| 02b-1b | Agent : boucle de connexion (keepalive, backoff, gigue, `Unauthenticated` fatal), détection des versions restic/rclone, test bout en bout « en ligne en moins de 5 s » | M | Fait |
| 02b-2a | `RenewCertificate` (serveur) et renouvellement automatique (agent, nouvelle clé) ; `UseSystemd` / `UseWindowsService` | M | Fait |
| 02b-2b | Révocation (flux coupé, reconnexion refusée) et hors ligne sous 90 s ; temps réel vers le front (SSE) | M | Fait |
| 02c | Scripts d'installation, agent rebrandable (W04), multi-architecture en CI (W05) | M | Fait |
| 02d | API et page Agents, assistant « Ajouter un agent », groupes et étiquettes (F44) | M | Fait |
| 03a | Contrat `ListDirectory`/`CommandResponse` ; agent : validation de chemin (racines, liens, exclusions), listage paginé de métadonnées, réponses sur le flux | L | Fait |
| 03b | Serveur : envoi et corrélation des requêtes, `GET /api/v1/agents/{id}/fs`, audit agrégé | M | Fait |
| 03c | Front : onglet « Fichiers » (arbre, liste, fil d'Ariane, pagination), panneau « Sélection » | M | Fait |
| 04a-1 | Destination (entité, CRUD, secrets chiffrés), OAuth Google intégré, repli `rclone authorize` | L | Fait |
| 04a-2 | `TestDestination` : contrat, RPC `GetDestinationSecrets`, premier lanceur de sous-processus de l'agent, endpoint de test | L | Fait |
| 04a-3 | Front : page Destinations (création guidée, test), étape « première destination » de l'assistant | M | Fait |
| 04b | Jobs (entité, CRUD sans planification), dépôts et mot de passe Restic (révélation avec TOTP), `GetJobSecrets` | L | Fait |
| 04c-1 | Exécuteur restic de l'agent : client `GetJobSecrets`, contrôle local des sources (liens résolus), séquence `snapshots` -> `init` -> `backup --json`, lecture de `status`/`summary` | L | Fait |
| 04c-2 | Contrat `RunJobNow`/`CancelRun`/`JobEvent`, file à un run (`ERROR_BUSY`), progression limitée à 1/s, annulation (signal puis kill) | L | Fait |
| 04d-1 | `RunJobNow` et `CancelRun` côté serveur (API auditée), stockage idempotent des `JobRun`, état `Lost` | L | Fait |
| 04d-2 | Bande passante (F12 : limite par job, plages horaires et jours, `--limit-upload`), API de lecture des runs | M | Fait |
| 04e | Front : Jobs et Exécutions (progression en temps réel par SSE), éditeur de limite d'envoi, `docs/RESTORE-MANUAL.md`, `v0.4.0` | L | Fait |
| 05a-1 | Planning côté serveur (cron 5 champs + fuseau, rattrapage, rétention), `SyncSchedule`, UI de planification avec aperçu | L | Fait |
| 05a-2 | Planning persistant de l'agent, exécution selon son horloge, rattrapage, rétention (`forget` + `prune`) | L | Fait |
| 05a-3 | Exécution hors ligne : cache chiffré des secrets par job, file persistante des `JobEvent` | L | Fait |
| 05b | Hooks, quotas et espace (F13) | M | Fait |
| 05c | Alertes e-mail par tâche (F36), tableau de bord et alertes visuelles | M | Fait |
| 06a-1 | Sources typées (domaine, jsonb, migration, protocole, API), contrôle restic ≥ 0.17 | M | Fait |
| 06a-2 | Module Docker de l'agent (CLI sans shell), `DiscoverDocker` et stockage de la découverte (F02) | M | Fait |
| 06a-3 | `DatabaseInstance`, dumps MariaDB / MySQL / PostgreSQL en flux (F01) | L | Fait |
| 06b | Restauration de base (F22) | M | Fait |
| 06c | Arrêt de projet Compose (F04), source `ComposeProject` (F05) | M | Fait |
| 06d | MongoDB, Redis, SQLite (F03 ; SQL Server reporté) | M | Fait |
| 06e | Front : onglet Docker, sources typées, instances, restauration, annulation, pastille Bases ; E2E, `v0.6.0` | M | Fait |
| 07a-1 | Lecture des snapshots : liste filtrée par tags (dont les snapshots d'une base), navigation d'un niveau, comparaison (F24), agent + serveur + API | M | Fait |
| 07a-2 | `RestoreFiles` vers le même agent (F21) puis vers un autre agent (F25) : sous-dossier horodaté de `restoreDirectory`, secrets temporaires, TOTP, audit renforcé, annulation | L | Fait |
| 07a-3 | Front : onglet Snapshots (liste, navigation, comparaison, restauration), choix du snapshot d'une base ; E2E | M | Fait |
| 07b-1 | Intégrité (F20) : `CheckRepository`, planification par dépôt, santé au tableau de bord | M | Fait |
| 07b-2 | Test de restauration automatique (F23) : `VerifyRestore`, rapport téléchargeable | M | Fait |
| 07b-3 | Protection contre la suppression (F26) : âge minimal sur toute rétention, `DeletionRequest` différée, TOTP | M | Fait |
| 07b-4 | Front : santé et contrôles des dépôts, tests de restauration, suppressions et protection ; E2E, `v0.7.0` | M | Fait |
| 08a-1 | Moteur de notifications, canal e-mail, reprise des alertes e-mail par tâche (F36 devient des règles du job), journal d'envoi | M | Fait |
| 08a-2 | Canaux HTTP (F30, F31) : webhook, Discord, Slack, Telegram, ntfy, Uptime Kuma, Healthchecks ; bornes S12 ; test d'envoi | M | Fait |
| 08a-3 | Événements surveillés (agent hors ligne, certificat, espace, intégrité, test de restauration, suppression), filtres, anti-rafale, reprise | M | Fait |
| 08a-4 | Front : canaux, règles, journal d'envoi ; E2E | M | Fait |
| 08b-1 | Modèles (W03) : éditeur, aperçu, réinitialisation | M | Fait |
| 08b-2 | Rapport hebdomadaire (F33), détection d'anomalies (F35) | M | Fait |
| 08b-3 | Front des modèles, du rapport et des anomalies ; E2E, `v0.8.0` | M | Fait |
| 09a | Contrat IPC, serveur de pipe dans l'agent, déclencheur `LocalTray` | M | Fait |
| 09b-1 | Client de barre des tâches Avalonia : projet `BackupHub.Tray`, transport IPC abstrait, icône et états, infobulle, menu | M | Fait |
| 09b-2 | Client de barre des tâches : fenêtre d'état, toasts, thème, FR/EN, marque de construction | M | Fait |
| 09c | Installeur WiX, signature Authenticode, commande `msiexec` dans l'assistant | M | Fait |
| 10a-1 | Modèles de jobs (F40) : `JobTemplate`, 4 modèles fournis, API, application à des agents ou à un groupe (tout ou rien) | M | Fait |
| 10a-2 | Export/import chiffré de la configuration (F45) : Argon2id + AES-GCM, aperçu des différences, fusion ou remplacement | M | Fait |
| 10a-3 | Front : modèles, page Administration > Configuration ; E2E | M | Fait |
| 10b-1 | Signature des paquets d'agent (Ed25519), clé publique à la construction, vérificateur dans l'agent | M | Fait |
| 10b-2 | Commande `UpdateAgent` : téléchargement, vérification, remplacement, redémarrage, retour arrière | L | Fait |
| 10b-3 | Déploiement par agent ou par groupe, progressif, avec état ; front ; E2E | M | Fait |
| 10c-1 | Passkeys (WebAuthn) comme second facteur | M | Fait |
| 10c-2 | Gestion des utilisateurs (rôles, désactivation, réinitialisation 2FA) et ré-authentification 2FA regroupée | M | Fait |
| 10c-3 | Durcissement : tests d'autorisation de tous les endpoints, `/security-review`, Trivy, dépendances | M | Fait |
| 10d-1 | Release : image multi-arch, binaires signés, sommes SHA-256, notes de version, workflow par marque | M | Fait (préversion `v1.0.0-rc.1` à publier, voir 10d-2) |
| 10d-2 | Documentation (`OPERATIONS.md`, `RESTORE-MANUAL.md`, `BRANDING-GUIDE.md`), exercices de reprise, `v1.0.0` | M | Guides, marque de démonstration et exercices locaux faits ; reste la préversion, les vérifications réelles (Google Drive, Windows 11, Raspberry Pi) et `v1.0.0` |

Les phases 11 à 13 seront découpées de la même façon au moment de les aborder.

## Jalons

- **Utilisable pour soi** : fin de la phase 05 (fichiers sauvegardés automatiquement vers Google Drive, restaurables avec `restic`, alerte e-mail en cas d'échec).
- **Utilisable pour un homelab Docker complet** : fin de la phase 06.
- **Version 1.0 distribuable en marque blanche** (Linux, Windows) : fin de la phase 10.
- **Couverture tous postes** (macOS, Android, iOS) : phases 11 à 13. L'ordre reflète la difficulté croissante ; les phases 11 et 12 peuvent être menées en parallèle de la 10.

## À court terme

Retours de la première mise en production (2026-12-19), par priorité. Chaque point devient une sous-étape (ou une branche `fix/`) avec son plan validé avant de coder.

| Priorité | Sujet | Constat et piste | Statut |
|---|---|---|---|
| 1 | Sauvegarde vers d'autres destinations (F10, F11) | Devient prioritaire : destinations supplémentaires via rclone (F10) et copie vers une seconde destination (F11). Sortir F10 et F11 de « Plus tard » dans `FEATURES.md`, puis découper (modèle `Destination.Type`, job à plusieurs destinations, UI, E2E). | À faire |
| 2 | Client Windows : URL de « Ouvrir la console » fausse | Le bouton ouvre l'adresse du canal des agents (`serverUrl` d'`agent.json`, port 9443 par défaut ; `AgentHost` la transmet telle quelle dans `IpcStatus.serverUrl`) au lieu de l'URL de l'interface web. Faux dès que les ports diffèrent. Piste : URL publique de la console paramétrée côté serveur et envoyée à l'agent (par exemple dans `Welcome`), avec surcharge locale possible dans `agent.json`. Correctif `fix/` (version de correctif). | Fait : `Welcome.console_url` porte `BackupHub:PublicUrl`, surcharge locale `consoleUrl` dans `agent.json`, entrée grisée sans l'une ni l'autre |
| 3 | Client Windows : modifier les dossiers sauvegardés depuis le client | Pouvoir changer les dossiers scrutés directement depuis la fenêtre du client. À préciser avant de coder : sources du job (côté serveur) ou racines navigables locales (`agent.json`). Touche le jeu fermé des requêtes IPC (`WINDOWS-CLIENT.md`) et, pour les racines, la règle S2 (configuration locale seulement, réservée à un administrateur local) : relecture `SECURITY.md` et ADR si besoin. | À faire |

## Après la v1

Voir la section « Plus tard » de `FEATURES.md` (F10 et F11 remontés dans « À court terme ») : Home Assistant (F32), Prometheus (F34), API publique (F42), OIDC (F43), gestion multi-tenant (F50 à F52, modèle de données préparé par ADR-0014).
