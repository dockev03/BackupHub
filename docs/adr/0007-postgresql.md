# ADR-0007 : PostgreSQL comme base de données

- **Statut** : Accepté
- **Date** : 2026-12-07

## Contexte

Données relationnelles (agents, jobs, runs, audit), volumétrie modeste, déploiement Docker.

## Décision

PostgreSQL via EF Core (Npgsql), migrations versionnées, appliquées au démarrage.

## Conséquences

- Types utiles (`text[]`, `jsonb`, `timestamptz`).
- Un conteneur supplémentaire à sauvegarder (`pg_dump`).

## Alternatives écartées

- **SQLite** : plus simple, mais concurrence d'écriture limitée avec les événements temps réel de plusieurs agents.
