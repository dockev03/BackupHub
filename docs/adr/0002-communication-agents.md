# ADR-0002 : gRPC bidirectionnel initié par l'agent, mTLS terminé par Kestrel

- **Statut** : Proposé (à confirmer par le spike de la phase 00)
- **Date** : 2026-12-07

## Contexte

Les agents tournent derrière des NAT et pare-feu variés. Le serveur doit pouvoir leur envoyer des requêtes (lister un dossier, lancer un job) et recevoir des événements en temps réel. L'authentification des agents doit être forte et révocable.

## Décision

- L'agent ouvre et maintient un flux **gRPC bidirectionnel** (`AgentGateway.Connect`) vers le serveur.
- Authentification par **certificat client (mTLS)** émis par une CA interne lors de l'enrôlement.
- Le TLS du canal agents est **terminé par Kestrel** sur un port dédié, pas par le reverse proxy de l'UI (sinon le certificat client est perdu). Un proxy en TCP passthrough reste possible.
- Contrat dans `BackupHub.Contracts` (fichiers `.proto`), documenté dans `PROTOCOL.md`.

## Conséquences

- Aucun port entrant sur les machines sauvegardées.
- Contrat fortement typé partagé serveur/agent.
- Deux points d'exposition sur le serveur (UI via proxy, gRPC direct).
- Gestion explicite de la corrélation requête/réponse sur le flux.

## Alternatives écartées

- **SignalR/WebSocket** : passe plus facilement derrière un proxy HTTP, mais mTLS moins naturel, typage plus faible.
- **Agent exposant une API** : ports entrants sur chaque machine, surface d'attaque élargie.
- **Polling HTTP** : latence et charge inutiles pour le navigateur de fichiers.

## Validation

_À compléter à la fin de la phase 00 : résultats du spike, comportement Linux/Windows, faisabilité single-file et Native AOT._
