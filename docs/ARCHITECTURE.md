# Architecture

## Vue d'ensemble

```
                       ┌─────────────────────────────────────────────┐
                       │  VPS dédié (Docker)                         │
                       │                                             │
 Navigateur ──HTTPS──> │  Reverse proxy ──> BackupHub.Server         │
 (mdp + TOTP)          │                    ├─ UI React (statique)   │
                       │                    ├─ API REST (/api)       │
                       │                    ├─ Planificateur         │
                       │                    └─ Endpoint gRPC agents  │<──┐
                       │                         (mTLS, port dédié)  │   │
                       │  PostgreSQL                                 │   │
                       └─────────────────────────────────────────────┘   │
                                                                         │ connexion
             ┌───────────────────────────┬───────────────────────────┐   │ sortante
             │                           │                           │   │ persistante
     ┌───────┴────────┐          ┌───────┴────────┐          ┌───────┴───┴────┐
     │ Agent Linux    │          │ Agent Linux    │          │ Agent Windows  │
     │ (systemd)      │          │ (Docker)       │          │ (service)      │
     │ restic, rclone │          │ restic, rclone │          │ restic, rclone │
     └───────┬────────┘          └───────┬────────┘          └───────┬────────┘
             └────────────── données chiffrées par Restic ───────────┘
                                         ▼
                                   Google Drive
```

## Composants

### BackupHub.Server

- **API REST** consommée par le front (`/api/v1/...`), protégée par cookie d'authentification Identity avec 2FA obligatoire.
- **Endpoint gRPC** dédié aux agents, sur un port Kestrel distinct, avec **mTLS** terminé par Kestrel (pas par le reverse proxy, sinon le certificat client est perdu). Voir ADR-0002.
- **Autorité de certification interne** : signe les certificats des agents à l'enrôlement et au renouvellement.
- **Registre des connexions** : agents actuellement connectés, dernier heartbeat, flux gRPC ouvert par agent.
- **Planificateur** : calcule les prochaines exécutions, envoie la définition des jobs aux agents. Les agents exécutent selon leur copie locale du planning (voir plus bas).
- **Coffre de secrets** : chiffrement au repos des tokens OAuth et mots de passe Restic (ASP.NET Core Data Protection avec clés persistées et protégées, voir `SECURITY.md`).
- **Audit** : journal append-only des actions sensibles.

### BackupHub.Agent

- Process unique, service système, exécuté avec les droits nécessaires à la lecture des sources (root / LocalSystem).
- **Initie** la connexion vers le serveur et la maintient (reconnexion avec backoff exponentiel + jitter).
- **Configuration locale** (`agent.json`) : URL du serveur, racines navigables autorisées, hooks autorisés, dossier de données. **Le serveur ne peut pas la modifier.**
- **Exécuteur** : lance `restic` et `rclone` en sous-processus avec les secrets passés par variables d'environnement, parse la sortie `--json`, remonte progression et résultat.
- **Planning local** : copie persistée des jobs qui lui sont assignés ; si le serveur est injoignable, les sauvegardes programmées s'exécutent quand même et les résultats sont mis en file d'attente puis remontés à la reconnexion.
- **Navigateur de fichiers** : liste un niveau de dossier à la fois, dans les racines autorisées, métadonnées uniquement.

### Moteur : Restic + rclone

- Un **dépôt Restic par couple (agent, destination)** sur Google Drive : `rclone:<remote>:<dossierRacine>/<agentId>`. La déduplication joue entre tous les jobs d'une même machine vers une même destination.
- Restic gère chiffrement (AES-256), déduplication, intégrité (`restic check`), rétention (`restic forget`, avec `--prune` une fois par semaine par défaut ou à chaque run selon le job).
- rclone fournit le backend Google Drive ; sa configuration est injectée par variables d'environnement `RCLONE_CONFIG_<NOM>_*` à chaque exécution, sans fichier de config persistant contenant le token.
- Un dépôt reste **restaurable sans BackupHub** avec `restic` + `rclone` + le mot de passe du dépôt.

### Clients de bureau (BackupHub.Tray)

Application Avalonia de barre des tâches Windows, dans la session utilisateur, qui dialogue uniquement avec l'agent local par named pipe. Voir `WINDOWS-CLIENT.md`. La barre de menus macOS (socket Unix) est prévue en phase 11, voir `MACOS-CLIENT.md`.

### Agents mobiles (BackupHub.Mobile) : prévus, phases 12 et 13

Pas encore développés ; conception retenue : applications .NET MAUI Android et iOS. Pas de connexion permanente : à chaque réveil (tâche de fond ou ouverture), l'app appelle `MobileGateway.CheckIn` (mTLS), sauvegarde si les conditions locales le permettent (Wi-Fi ou 4G/5G autorisée, en charge, batterie), puis rapporte. Pas de navigation distante dans leurs fichiers. Voir `MOBILE-CLIENTS.md`.

### Accès à l'interface

Kestrel écoute directement en HTTPS (certificat auto-signé généré au premier démarrage ou certificat fourni) et optionnellement en HTTP. L'interface est donc joignable sur `https://<IP>:8443` sans intermédiaire ; un reverse proxy reste possible et se déclare comme proxy de confiance (ADR-0012).

### Sources de bases de données

Les dumps de bases sont envoyés en flux dans Restic (`--stdin-from-command`), sans fichier temporaire. L'intégration Docker (découverte des conteneurs, `docker exec`, arrêt temporaire d'une stack) est un module de l'agent **désactivé par défaut**. Voir `DATABASES.md`.

### Notifications

Le serveur évalue les événements (échec, reprise, retard, anomalie) et les diffuse vers les canaux configurés : SMTP, webhook, Discord, Slack, Telegram, ntfy, Uptime Kuma push, Healthchecks. Modèles Fluid personnalisables, aux couleurs de la marque. Le rapport hebdomadaire est un job interne du serveur.

### Marque blanche

Toute la présentation (nom, logos, couleurs, textes, e-mails) provient d'un `IBrandProvider`. Les éléments liés à l'installation (noms de service, chemins, MSI) sont fixés à la construction. Voir `WHITE-LABEL.md`.

### Front (React)

- SPA servie par le serveur, communication uniquement avec `/api/v1`.
- Mises à jour temps réel (état des agents, progression d'un job) via **Server-Sent Events** (`GET /api/v1/events`, filtré par tenant) : le serveur notifie, le front relit l'API (ADR-0015).

## Flux principaux

### Enrôlement d'un agent

1. L'admin crée un jeton d'enrôlement dans l'UI (usage unique, TTL court).
2. Il installe l'agent avec l'URL du serveur et le jeton.
3. L'agent vérifie que le certificat TLS du serveur est signé par la CA dont l'**empreinte** lui a été fournie avec le jeton (pas de confiance aveugle à la première connexion, même en accès par IP), génère une paire de clés localement, envoie un CSR + le jeton sur le RPC `Enroll` (seul RPC accessible sans certificat client).
4. Le serveur valide le jeton, le consomme, signe le certificat, enregistre l'agent.
5. L'agent stocke clé privée et certificat localement (droits restreints), puis ouvre le flux principal en mTLS.

### Exécution d'une sauvegarde

1. Déclenchement : planning local de l'agent ou commande `RunJobNow` depuis l'UI.
2. L'agent demande les secrets du job (`GetJobSecrets`) si connecté, sinon utilise son cache local chiffré (ADR-0005).
3. Hook pré-sauvegarde (si défini localement), puis `restic backup --json`, puis `restic forget` selon la rétention (`--prune` quand il est dû), puis hook post-sauvegarde.
4. Événements de progression et résultat final remontés au serveur, stockés dans `JobRun`.

### Navigation dans l'arborescence

1. L'UI appelle `GET /api/v1/agents/{id}/fs?path=...`.
2. Le serveur envoie une requête `ListDirectory` sur le flux de l'agent, avec un identifiant de corrélation et un timeout.
3. L'agent vérifie que le chemin est dans une racine autorisée (après normalisation et résolution des liens), liste un niveau, répond.
4. Le serveur renvoie la réponse à l'UI. Rien n'est mis en cache côté serveur au-delà de la requête.

## Choix structurants

| Sujet | Choix | ADR |
|---|---|---|
| Moteur de sauvegarde | Restic + rclone, pas de format maison | ADR-0001 |
| Communication agents | gRPC bidirectionnel, connexion initiée par l'agent, mTLS | ADR-0002 |
| Langage | .NET 10 serveur et agent | ADR-0003 |
| Front | React + Tailwind + shadcn/ui | ADR-0004 |
| Secrets et exécution hors ligne | Secrets chiffrés au repos, cache local chiffré côté agent | ADR-0005 |
| Authentification UI | Identity + TOTP obligatoire, passkeys en option (second facteur) | ADR-0006, ADR-0018 |
| Base de données | PostgreSQL | ADR-0007 |
| Bases de données en flux | `restic --stdin-from-command`, commandes construites par l'agent | ADR-0008 |
| Marque blanche et licence | Une instance = un propriétaire, MIT | ADR-0009 |
| Client Windows | Tray + named pipe vers le service local | ADR-0010 |
| Mise à jour des agents | Paquets signés, vérifiés par l'agent | ADR-0011 |
| Accès à l'interface | Direct sur IP:port en HTTPS (auto-signé) ou HTTP, reverse proxy optionnel | ADR-0012 |
| Clients mobiles (phases 12 et 13) | .NET MAUI, synchronisation par réveils, hors store | ADR-0013 (proposé) |
| Multi-tenant | `TenantId` et filtres globaux dès la v1, un seul tenant exposé | ADR-0014 |
| Temps réel navigateur | Server-Sent Events, notifications filtrées par tenant, flux à durée de vie bornée | ADR-0015 |
| Retour OAuth de Google | Anonyme, authentifié par le `state` à usage unique | ADR-0016 |
| Export et import de la configuration | Fichier `.bhcfg` chiffré par phrase de passe (Argon2id, AES-256-GCM) | ADR-0017 |

## Hors périmètre (v1)

- Gestion multi-tenant / organisations (F50 à F52) : le modèle de données est préparé (ADR-0014), mais la v1 n'expose qu'un tenant.
- Destinations autres que Google Drive (F10) et copie vers une seconde destination (F11) : prévues plus tard, l'architecture via rclone ne doit pas les empêcher.
- API publique, OIDC, Prometheus, intégration Home Assistant dédiée (voir `FEATURES.md`).
- Sauvegarde d'images disque complètes.
- Publication sur les stores (App Store, Google Play, Mac App Store) : distribution directe uniquement.
- Haute disponibilité du serveur central.
