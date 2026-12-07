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

## Critères d'acceptation

- [ ] Agent Linux enrôlé et visible « en ligne » en moins de 5 s après démarrage.
- [ ] Agent Windows 11 enrôlé et visible « en ligne ».
- [ ] Jeton expiré, inconnu ou déjà consommé : refus avec message générique (tests).
- [ ] Enrôlement avec une mauvaise empreinte de CA : l'agent refuse de se connecter et n'envoie pas le jeton (test).
- [ ] Enrôlement fonctionnel avec un serveur adressé par IP (sans nom de domaine).
- [ ] RPC `AgentGateway` sans certificat, avec certificat d'une autre CA ou révoqué : refus (tests d'intégration).
- [ ] L'identité de l'agent est issue du certificat : un message prétendant un autre `agent_id` n'a aucun effet (test).
- [ ] Arrêt de l'agent : passage « hors ligne » dans l'UI sous 90 s ; redémarrage : retour en ligne automatique.
- [ ] Révocation : flux coupé immédiatement, reconnexion refusée.
- [ ] Renouvellement de certificat testé (durée de validité réduite en test).
- [ ] Aucun secret (jeton, clé) dans les logs serveur ou agent (test sur les logs capturés).
- [ ] Un build avec une marque de test produit un service et des dossiers portant le nom de cette marque.
- [ ] Agent fonctionnel sur Raspberry Pi (linux-arm64).
- [ ] Filtrage des agents par groupe et par étiquette.
