# Phase 02 : Agents, enrôlement et connexion

## Objectif

Pouvoir enrôler un agent Linux et un agent Windows, les voir en ligne dans l'UI, et les révoquer.

## Périmètre

### Serveur
- **CA interne** : génération au premier démarrage (clé ECDSA P-256 ou RSA 3072), stockée dans `data/ca` (`0600`). Signature de CSR, émission de certificats agents (durée par défaut 90 jours, EKU client auth).
- Endpoint gRPC dédié (port configurable) : service `Enrollment` sans certificat client, service `AgentGateway` avec mTLS obligatoire (validation : chaîne vers la CA interne, non expiré, non révoqué, agent `Active`).
- Jetons d'enrôlement : création (UI), stockage haché, usage unique, TTL, rate limiting sur `Enroll`.
- `Connect` : traitement de `Hello` (mise à jour des infos agent), `Heartbeat` (mise à jour `LastSeenAt`, disques), registre en mémoire des agents connectés (thread-safe), envoi de `Welcome`.
- Un seul flux actif par agent : une nouvelle connexion remplace l'ancienne proprement.
- `RenewCertificate` : renouvellement quand il reste moins de 30 jours.
- Révocation : `Agent.Status = Revoked`, certificats révoqués, flux actif fermé immédiatement.
- API REST : `GET /api/v1/agents`, `GET /api/v1/agents/{id}`, `PATCH /api/v1/agents/{id}` (nom), `POST /api/v1/agents/{id}/revoke`, `POST /api/v1/enrollment-tokens`, `GET /api/v1/enrollment-tokens`.
- Notifications temps réel vers le front (SSE ou SignalR navigateur) : agent connecté / déconnecté.
- Audit : création de jeton, enrôlement, révocation, renouvellement.

### Agent
- Hôte générique .NET (`Microsoft.Extensions.Hosting`) avec intégration systemd (`UseSystemd`) et service Windows (`UseWindowsService`).
- Chargement et validation de `agent.json`.
- Premier démarrage : génération de la clé privée locale, CSR, appel `Enroll` avec le jeton passé en argument/variable d'environnement, stockage du certificat. Clé privée : fichier `0600` root (Linux), protégée par DPAPI machine ou magasin de certificats machine (Windows).
- Vérification de l'**empreinte de la CA** fournie avec le jeton dès la première connexion (aucune confiance aveugle), puis épinglage pour les connexions suivantes.
- Certificat TLS du canal agents (port 9443 par défaut) émis par la CA interne avec SAN IP et DNS configurables.
- Boucle de connexion : `Hello`, heartbeats, reconnexion avec backoff + jitter, renouvellement automatique du certificat.
- Détection des versions de `restic` et `rclone` (absents = champ vide, sans erreur fatale à ce stade).
- Scripts `deploy/agent/install.sh` et `deploy/agent/install.ps1` (versions épinglées des binaires, vérification SHA-256).
- **Agent rebrandable** (W04) : propriétés MSBuild alimentées par `branding/<marque>/agent-brand.json` (nom de service, nom affiché, nom du binaire, dossiers) ; scripts d'installation générés depuis des modèles.
- **Multi-architecture** (W05) : publication `linux-x64`, `linux-arm64`, `win-x64` en CI.

### Groupes et étiquettes (F44)
- Entités `AgentGroup`/`AgentTag`, API CRUD, filtres dans la liste des agents, affectation multiple.

### Front
- Page Agents : tableau, statut temps réel, détail agent (infos, racines, hooks, certificat), renommage, révocation avec confirmation.
- Assistant « Ajouter un agent » : création de jeton, affichage unique, commandes d'installation Linux/Windows prêtes à copier.

## Découpage en sous-étapes

La phase dépasse 3 fonctionnalités par sous-étape : elle est livrée en huit sous-étapes regroupées par code touché (2b-1 redécoupée en 2b-1a serveur et 2b-1b agent, 2b-2 en 2b-2a certificats et service, 2b-2b présence et temps réel). `v0.2.0` marque la phase complète.

| Sous-étape | Code touché | Contenu |
|---|---|---|
| 2a-1 CA et enrôlement (serveur) | Domain, Application, Infrastructure, Server, Contracts | CA interne (ECDSA P-256, 10 ans) et certificat du canal agents ; jetons d'enrôlement (`POST/GET /api/v1/enrollment-tokens`, audit) ; RPC `Enroll` (signature de CSR, limitation de débit, refus générique, tenant du jeton) |
| 2a-2 Enrôlement (agent) | Agent | Hôte générique, `agent.json` validé ; clé privée et CSR, stockage protégé ; enrôlement avec vérification de l'empreinte CA avant envoi du jeton |
| 2b-1a Canal mTLS (serveur) | Domain, Application, Infrastructure, Server, Contracts | `AgentGateway` en mTLS ; `Connect`, `Hello`, `Heartbeat`, `Welcome`, registre à flux unique |
| 2b-1b Connexion (agent) | Agent | Boucle de connexion (keepalive, backoff, gigue, `Unauthenticated` fatal), versions restic/rclone, test bout en bout « en ligne en moins de 5 s » |
| 2b-2a Certificats et service | Contracts, Infrastructure, Server, Agent | `RenewCertificate` et renouvellement automatique ; intégration systemd et service Windows |
| 2b-2b Présence et temps réel | Domain, Infrastructure, Server, web | Révocation (`POST /api/v1/agents/{id}/revoke`, flux coupé, reconnexion refusée) ; hors ligne sous 90 s ; temps réel vers le front (SSE, ADR-0015) |
| 2c Distribution | deploy, CI, Agent | Scripts d'installation, agent rebrandable (W04), multi-architecture (W05) |
| 2d Interface | Server, web | API (hors révocation, livrée en 2b-2b) et page Agents, assistant « Ajouter un agent », groupes et étiquettes (F44) |

## Critères d'acceptation

- [x] Agent Linux enrôlé et visible « en ligne » en moins de 5 s après démarrage.
- [ ] Agent Windows 11 enrôlé et visible « en ligne ».
- [x] Jeton expiré, inconnu ou déjà consommé : refus avec message générique (tests).
- [x] Enrôlement avec une mauvaise empreinte de CA : l'agent refuse de se connecter et n'envoie pas le jeton (test).
- [x] Enrôlement fonctionnel avec un serveur adressé par IP (sans nom de domaine).
- [x] RPC `AgentGateway` sans certificat, avec certificat d'une autre CA ou révoqué : refus (tests d'intégration).
- [x] L'identité de l'agent est issue du certificat : un message prétendant un autre `agent_id` n'a aucun effet (test).
- [ ] Arrêt de l'agent : passage « hors ligne » dans l'UI sous 90 s ; redémarrage : retour en ligne automatique.
- [x] Révocation : flux coupé immédiatement, reconnexion refusée.
- [x] Renouvellement de certificat testé (durée de validité réduite en test).
- [x] Aucun secret (jeton, clé) dans les logs serveur ou agent (test sur les logs capturés).
- [ ] Un build avec une marque de test produit un service et des dossiers portant le nom de cette marque.
- [ ] Agent fonctionnel sur Raspberry Pi (linux-arm64).
- [ ] Filtrage des agents par groupe et par étiquette.

## Notes de réalisation

### 2a-1 CA et enrôlement (serveur)

- **CA interne** : ECDSA P-256, validité 10 ans, générée au premier démarrage dans `data/ca` (`ca.crt`, `ca.key` en `0600`, dossier `0700`). Sujet neutre (`CN=Agent CA <suffixe aléatoire>`, marque blanche). Si un seul des deux fichiers est présent, le serveur refuse de démarrer au lieu de régénérer une CA (tous les agents devraient être ré-enrôlés). Empreinte SHA-256 journalisée au démarrage (`Agents CA fingerprint`).
- **Certificats agents** : la requête PKCS#10 est vérifiée (signature, taille, données en trop) ; clés acceptées : ECDSA P-256/P-384, RSA 3072 et plus. Le sujet et les extensions demandés sont ignorés : `CN` = identifiant de l'agent, EKU client auth uniquement, validité `BackupHub:Agents:CertificateLifetime` (90 jours par défaut), numéro de série aléatoire de 128 bits.
- **Certificat du canal agents** : émis par la CA (`data/agents-tls`), SAN IP et DNS de `BackupHub:Agents:SubjectAltNames` (par défaut l'hôte de l'URL publique plus `localhost`), réémis à 30 jours de l'expiration, au changement des noms ou de la CA.
- **Épinglage de la CA (écart technique)** : sous Linux, .NET retire la racine auto-signée de la chaîne TLS envoyée par Kestrel, même fournie dans `ServerCertificateChain`. Le certificat du canal embarque donc la CA dans une extension privée non critique (OID `1.2.840.113556.1.8000.2554.5940.327.48164.16833.46061.6962874.6474770`, dérivé d'un GUID selon la méthode documentée par Microsoft pour les OID privés ; l'arc UUID `2.25` a été écarté car Windows ne lit pas un arc de 128 bits). L'agent l'extrait, compare son SHA-256 à l'empreinte fournie avec le jeton, puis vérifie que le certificat du serveur est signé par cette CA, avant tout envoi (`AgentChannelTrust` dans `BackupHub.Contracts`, partagé avec l'agent). Un certificat forgé qui recopie la vraie CA échoue à la vérification de signature (test). Décision validée par le propriétaire ; voir `PROTOCOL.md`.
- **Isolation des surfaces** : le port agents ne sert que les chemins gRPC `/backuphub.v1.*` et les ports de l'UI ne les servent jamais ; la décision porte sur le port local de la connexion, que le client ne choisit pas (au contraire de l'en-tête `Host`).
- **Jetons** : 256 bits aléatoires (base64url), seul le SHA-256 est stocké ; réponse de création en `Cache-Control: no-store`. Liste sans valeur ni hash. Administrateurs uniquement.
- **`Enroll`** : refus identique (`PERMISSION_DENIED`, « Enrollment refused. ») pour un jeton inconnu, expiré ou consommé ; requête de certificat invalide : `INVALID_ARGUMENT`, le jeton reste utilisable ; informations d'agent invalides (OS, architecture, longueurs, caractères de contrôle) : `INVALID_ARGUMENT` ; limitation par IP : `RESOURCE_EXHAUSTED`. La consommation du jeton est protégée par un contrôle de concurrence optimiste : deux enrôlements simultanés avec le même jeton n'en créent qu'un (test).
- **Tenant** : le tenant vient du jeton (recherche de plateforme par hash, `IPlatformAgentDirectory`), puis toutes les requêtes sont filtrées ; l'agent et son certificat appartiennent au tenant du jeton (test).
- **Audit** : `EnrollmentTokenCreated`, `AgentEnrolled`, `AgentEnrollmentRefused` (raison `token` ou `request`). Le refus d'un jeton inconnu est un événement de plateforme (sans tenant).
- **Couverture des critères** : jeton expiré, inconnu ou consommé (côté serveur), serveur adressé par IP (côté serveur, avec un client de test qui vérifie l'empreinte comme le fera l'agent) et absence de jeton dans les logs serveur sont testés ; les critères qui portent sur l'agent lui-même sont cochés à partir de la 2a-2.

### 2a-2 Enrôlement (agent)

- **Commandes** : `agent [run] --config <agent.json>` (service) et `agent enroll --config <agent.json> [--token-stdin]` (une seule fois, lancée par les installeurs). Le jeton vient de la variable `AGENT_ENROLL_TOKEN`, retirée de l'environnement dès sa lecture, ou de l'entrée standard ; un argument `--token` est refusé (les arguments d'un processus sont lisibles par les autres utilisateurs). Codes de sortie : `0` succès, `1` échec, `2` usage, `3` agent déjà enrôlé.
- **Configuration** : `agent.json` est la seule source de configuration (ni variable d'environnement ni argument ne peuvent élargir racines ou hooks). Validation au démarrage : `serverUrl` en https sans chemin, empreinte SHA-256 de la CA, chemins absolus et déjà normalisés (pas de segment `..`), noms et commandes de hooks, délais de 1 s à 24 h, `docker.allowExec` et `docker.allowStopContainers` refusés sans `docker.enabled`. Les sections `tray` et `updates` sont ignorées jusqu'aux phases 09 et 10.
- **Identité** : clé ECDSA P-256 générée sur la machine, requête PKCS#10 sans information sensible (le serveur ignore le sujet). Stockage dans `<dataDirectory>/identity` : `agent.key`, `ca.crt`, puis `agent.crt` écrit en dernier, qui marque un enrôlement complet. Chaque fichier est écrit dans un fichier temporaire vidé sur disque puis renommé. Linux : clé PKCS#8 en `0600`, dossier en `0700`. Windows : clé chiffrée par DPAPI (portée machine, entropie propre à l'agent), dossier sans héritage réservé à SYSTEM, Administrateurs et au compte de l'agent. Paquet ajouté : `System.Security.Cryptography.ProtectedData` (MIT), validé par le propriétaire.
- **Vérification de la CA** : pendant la poignée de main TLS, l'agent exige un nom (IP ou DNS) conforme au certificat du serveur et la CA embarquée à l'empreinte attendue, signataire du certificat (`AgentChannelTrust`). Sinon la connexion est coupée avant toute requête : le jeton n'est pas envoyé (test d'intégration avec le vrai serveur).
- **Contrôle de la réponse** : rien n'est stocké si la CA renvoyée n'a pas l'empreinte attendue, si le certificat ne nomme pas l'`agent_id`, ne porte pas la clé générée, n'est pas en client auth ou n'est pas signé par la CA (tests).
- **Mode service** : `run` refuse de démarrer tant que l'agent n'est pas enrôlé, ou si l'identité est incomplète ou incohérente (certificat d'une autre clé). La connexion `Connect` arrive en 2b-1, `UseSystemd` et `UseWindowsService` en 2b-2a.
- **Couverture des critères** : mauvaise empreinte (jeton non envoyé, non consommé), serveur adressé par IP, nom absent du certificat, jeton refusé, agent déjà enrôlé et absence du jeton dans les logs de l'agent et du serveur sont testés de bout en bout (`AgentEnrollmentTests`). Le critère « aucun secret dans les logs » reste ouvert jusqu'au canal mTLS (2b-1), qui fera transiter d'autres secrets.

### 2b-1a Canal mTLS (serveur)

- **Contrat** : `agent_gateway.proto` ne déclare que `Connect` ; `GetJobSecrets` et `RenewCertificate` arrivent avec les sous-étapes qui les utilisent. `AgentMessage` porte `Hello` et `Heartbeat`, `ServerMessage` porte `Welcome { agent_id, protocol_version, heartbeat_interval_seconds, server_time_unix_ms }`. `DiskUsage { mount_point, total_bytes, free_bytes }`. Aucun message ne contient d'identifiant d'agent émis par l'agent : l'identité est le certificat.
- **Authentification** : schéma `AgentCertificate` (paquet `Microsoft.AspNetCore.Authentication.Certificate`, déjà épinglé et validé par le spike de la phase 00), réservé à `AgentGateway` par une politique dédiée ; `Enroll` reste anonyme sur le même port. Chaîne vers la seule CA interne (`CustomRootTrust`, jamais le magasin de l'OS), période de validité, EKU client auth, puis recherche de l'empreinte SHA-256 en base (recherche de plateforme `ResolveActiveAgentByCertificateAsync`, identifiants seulement) : certificat connu et non révoqué, agent `Active`, `CN` égal à l'identifiant de l'agent. Les claims `agent_id` et `tenant_id` viennent de la base via le certificat, jamais de la requête (S19). Tout refus répond 401, soit `UNAUTHENTICATED`, que l'agent traitera comme fatal (2b-1b). La recherche en base a lieu à chaque connexion (pas de cache) : une révocation en base refuse la connexion suivante.
- **`Connect`** : `Hello` obligatoire en premier (`INVALID_ARGUMENT` sinon). `protocol_version` = `1` ; une autre version majeure reçoit `FAILED_PRECONDITION` avec un message explicite. `AgentInfo` est validé comme à l'enrôlement, racines (64 au plus, 4096 caractères) et noms de hooks (64 au plus, 64 caractères) sont validés puis enregistrés pour affichage (lecture seule, S2). `Hello` et chaque `Heartbeat` mettent à jour `LastSeenAt` (jamais en arrière). Les disques du heartbeat sont validés et bornés (64, libre inférieur ou égal au total) mais pas stockés ; `running_run_id` vide ou UUID. Tout autre message : `INVALID_ARGUMENT`.
- **Registre** : `IConnectedAgents` en mémoire (verrou, opérations courtes). Un seul flux par agent : un nouveau flux ferme le précédent, qui se termine en `ABORTED` ; un flux remplacé qui se termine tard ne retire pas son successeur (tests unitaires et d'intégration). L'état en ligne affiché viendra de ce registre et de `LastSeenAt` (2b-2b, 2d).
- **Configuration** : `BackupHub:Agents:HeartbeatInterval` (30 s par défaut, de 5 s à 10 min), transmis dans `Welcome`.
- **Couverture des critères** : refus sans certificat, avec un certificat d'une autre CA (même sujet), signé par la CA mais inconnu en base, nommant un autre agent, révoqué, agent révoqué ; identité issue du certificat (un `Hello` décrivant une autre machine ne modifie que l'émetteur) ; tenant de l'agent (`AgentGatewayTests`). Le critère « en ligne en moins de 5 s » attend la boucle de l'agent (2b-1b) ; « aucun secret dans les logs » reste ouvert jusqu'à `GetJobSecrets` et `RenewCertificate`.

### 2b-1b Connexion (agent)

- **Canal** : `run` ouvre `Connect` en mTLS avec le certificat de `<dataDirectory>/identity`, rechargé à chaque tentative (prépare le renouvellement en 2b-2a). Le serveur n'est accepté que signé par la CA **épinglée à l'enrôlement** (`ca.crt`) et avec un nom conforme à l'adresse (`AgentChannelTrust`), jamais d'après `caFingerprint` relu dans `agent.json`. Keepalive HTTP/2 : PING après 15 s de silence, connexion fermée sans réponse sous 5 s ; connexion TCP limitée à 15 s ; messages de 4 Mo au plus.
- **Séquence** : `Hello` (version de protocole, `AgentInfo`, racines et noms de hooks d'`agent.json`), puis `Welcome` attendu 30 s au plus et vérifié (même `agent_id` que le certificat, même version majeure, intervalle de 5 s à 10 min), puis un `Heartbeat` à l'intervalle reçu. Les disques du heartbeat sont les volumes qui portent les racines autorisées et le dossier de données (sans doublon, 64 au plus, libre borné par le total).
- **Reconnexion** : backoff exponentiel 1 s, 2 s, 4 s... plafonné à 60 s, chaque délai multiplié par un facteur aléatoire de 0,8 à 1,2 ; remis à 1 s après un `Welcome` valide. `ABORTED` (flux remplacé), coupure réseau, keepalive sans réponse, serveur non reconnu, `Welcome` invalide ou absent et fin normale du flux : reconnexion. `FAILED_PRECONDITION` (version incompatible) : reconnexion directement au palier de 60 s, une mise à jour du serveur pouvant résoudre le problème.
- **Identité refusée** : `UNAUTHENTICATED` est fatal. L'agent journalise une erreur critique, s'arrête sans nouvelle tentative et sort avec le code `4` (à déclarer en `RestartPreventExitStatus` dans l'unité systemd en 2c).
- **Versions restic et rclone** : `<binaire> version` lancé sans shell, avec ce seul argument, sortie lue sur 4 Ko au plus, arrêt du processus après 5 s. Binaire absent, en échec, muet ou trop lent : version vide et avertissement, sans erreur fatale. Détection à chaque `Hello`, pour qu'une mise à jour des binaires soit vue à la reconnexion. Emplacement : `resticPath` et `rclonePath` d'`agent.json` (absolus), sinon le fichier à côté de l'exécutable de l'agent ; jamais de recherche dans le `PATH` (l'agent tourne en root).
- **Configuration** : `agent.json` refuse désormais plus de 64 racines, une racine de plus de 4096 caractères et plus de 64 hooks, que le serveur refuserait dans `Hello` (l'agent ne pourrait jamais se connecter).
- **Couverture des critères** : « en ligne en moins de 5 s » mesuré de bout en bout du démarrage du service à sa présence dans le registre avec `LastSeenAt` renseigné, puis heartbeat à l'intervalle de `Welcome` ; reconnexion après un flux remplacé ; arrêt définitif avec le code `4` pour un agent révoqué (`AgentConnectionTests`). Backoff, gigue, classement des erreurs, validation de `Welcome`, choix des disques et détection des versions (sorties réelles, binaire absent, en échec, bloqué, bavard) en tests unitaires.

### 2b-2a Certificats et service

- **Contrat** : RPC `RenewCertificate(csr_der) -> certificate_der` sur `AgentGateway` (mTLS) ; `Welcome` porte `certificate_renewal_window_seconds`. Détail dans `PROTOCOL.md`, section « Renouvellement du certificat ».
- **Serveur** : option `BackupHub:Agents:CertificateRenewalWindow` (30 jours par défaut, d'une minute à 364 jours, plus courte que `CertificateLifetime`, sinon refus de démarrer). Le renouvellement n'est accepté que dans la fenêtre (`FAILED_PRECONDITION` sinon), pour une requête valide et une **nouvelle clé** (`INVALID_ARGUMENT` sinon) ; le certificat suit les règles de l'enrôlement (`CN` = agent, client auth, durée configurée) et reste dans le tenant de l'agent (S19). Audit `AgentCertificateRenewed`.
- **Un certificat en usage** : le premier `Hello` authentifié par un certificat révoque les autres certificats de l'agent ; un renouvellement révoque un successeur encore inutilisé. L'ancien certificat reste donc valide jusqu'à la reconnexion avec le nouveau : un agent arrêté entre la réponse et l'écriture du fichier ne perd pas son identité. Décision validée par le propriétaire.
- **Agent** : vérification après chaque `Welcome`, puis à l'ouverture de la fenêtre (au plus tard toutes les heures) ; nouvelle clé ECDSA P-256, réponse vérifiée comme à l'enrôlement (`IssuedCertificateCheck`, partagé avec `EnrollmentResponseValidator`), écriture de `agent.next.key` puis `agent.next.crt`, puis renommage sur la paire courante, clé d'abord. Au chargement, une paire en attente complète et cohérente est promue (y compris après un renommage interrompu), une paire incomplète ou incohérente est supprimée. Le flux est ensuite rouvert sans délai avec le nouveau certificat. Échec (refus, réponse invalide, disque) : avertissement et nouvel essai après 5 min, sans couper le flux.
- **Service** : `run` intègre systemd (`Type=notify`, arrêt sur `SIGTERM`) et le gestionnaire de services Windows (paquets `Microsoft.Extensions.Hosting.Systemd` et `Microsoft.Extensions.Hosting.WindowsServices`, MIT, validés par le propriétaire). Hors gestionnaire de services, rien ne change (durée de vie console). Les logs restent en JSON sous systemd (l'intégration est enregistrée avant la journalisation). L'unité systemd et l'installation du service Windows arrivent avec les scripts d'installation (2c) ; la vérification sous systemd et sous Windows y sera faite à la main et documentée.
- **Couverture des critères** : renouvellement de bout en bout avec l'agent réel (fenêtre élargie après l'enrôlement, nouvelle clé, ancien certificat refusé, reconnexion, aucun fichier en attente) et absence du jeton d'enrôlement et des clés dans les logs de l'agent et du serveur (`AgentConnectionTests`) ; règles du serveur (fenêtre, même clé, requête invalide, sans certificat, agent révoqué, successeur inutilisé, ancien certificat après usage du nouveau, tenant) dans `CertificateRenewalTests` ; reprise d'un renouvellement interrompu et calendrier en tests unitaires.

### 2b-2b Présence et temps réel

- **Révocation** : `POST /api/v1/agents/{id}/revoke`, administrateurs uniquement, antiforgery. Dans une seule transaction, l'agent passe `Revoked` et tous ses certificats sont révoqués ; puis audit `AgentRevoked` (`Details.certificates`), événement `revoked` et fermeture du flux ouvert en `UNAUTHENTICATED` (« Agent revoked. »), que l'agent traite comme fatal (code de sortie `4`). Réponses : `204`, y compris pour un agent déjà révoqué (rien ne change, pas de second audit) ; `404` pour un agent inconnu ou d'un autre tenant (S19). La reconnexion est refusée par l'authentification par certificat (2b-1a). La base est écrite avant la fermeture du flux et `Connect` relit le statut après l'inscription au registre : une révocation pendant un `Hello` ne laisse pas de flux ouvert. Cette course n'est pas reproduite par un test automatisé (fenêtre de quelques millisecondes sans point d'injection) ; l'ordre des opérations est documenté dans le code et dans `PROTOCOL.md`.
- **Hors ligne** : l'état n'est pas stocké (`DATA-MODEL.md`) ; en ligne = flux ouvert dans le registre. Option `BackupHub:Agents:OfflineAfter` (90 s par défaut, de 6 s à 1 h, plus longue que `HeartbeatInterval`, sinon refus de démarrer) : chaque message réarme le délai, un flux muet est fermé en `UNAVAILABLE` (l'agent, s'il est encore là, se reconnecte). Un arrêt propre de l'agent ferme le flux et le fait passer hors ligne immédiatement ; au redémarrage, il se reconnecte en une seconde environ.
- **Événements** : le registre publie `online` au premier flux d'un agent (pas au remplacement d'un flux) et `offline` au retrait effectif ; la révocation publie `revoked`. Le tenant de l'événement vient du certificat ou de la ligne de l'agent, jamais d'une requête. Diffusion en mémoire (`IAgentEvents`), un canal borné à 64 événements par abonné, filtré par tenant dès l'abonnement.
- **SSE** (ADR-0015) : `GET /api/v1/events`, politique `Reader`, tenant de la session. Événement `agent` `{ agentId, state, at }` (sans tenant), `ping` à l'ouverture puis toutes les 15 s, `Cache-Control: no-store`, `X-Accel-Buffering: no`. Flux fermé après `BackupHub:Ui:EventsStreamLifetime` (5 min) pour que le navigateur le rouvre et que la session soit revérifiée ; `BackupHub:Ui:EventsStreamsPerUser` flux par utilisateur (5), `429` au-delà. Choix validés par le propriétaire.
- **Front** : `useServerEvents()` (`src/web/src/events/serverEvents.ts`), monté dans le gabarit de l'application connectée. Un événement `agent` valide invalide la clé TanStack `['agents']`, utilisée par la page Agents (2d) ; les données invalides sont ignorées. Un flux refusé (fermé par le navigateur) fait relire la session : expirée, le parcours « session expirée » habituel s'applique ; valide, le flux est rouvert après 5 s, puis un délai doublé jusqu'à 60 s. Aucun texte visible, donc aucune clé i18n.
- **Couverture des critères** : révocation (flux terminé en `UNAUTHENTICATED` en moins de 2 s, certificats révoqués, audit, reconnexion refusée, idempotence, autre tenant, `Viewer`, antiforgery), flux muet fermé et agent hors ligne, heartbeats qui maintiennent le flux, SSE (sans session, en-têtes, filtrage par tenant, durée de vie, limite par utilisateur) dans `AgentPresenceTests` ; bout en bout avec l'agent réel (hors ligne à l'arrêt, en ligne au redémarrage, arrêt définitif avec le code `4` après révocation) dans `AgentConnectionTests` ; registre, diffusion et limiteur en tests unitaires ; hook front en Vitest. Le critère « hors ligne dans l'UI sous 90 s » sera coché en 2d avec la page Agents (décision du propriétaire).
