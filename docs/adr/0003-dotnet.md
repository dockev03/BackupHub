# ADR-0003 : .NET 10 pour le serveur et l'agent

- **Statut** : Accepté
- **Date** : 2026-12-07

## Contexte

Le mainteneur maîtrise C#/.NET. L'agent doit tourner sous Linux (x64, arm64) et Windows 11 en service.

## Décision

.NET 10 (LTS) pour le serveur et l'agent. Agent publié en **self-contained single-file** ; Native AOT évalué en phase 00 mais non requis.

## Conséquences

- Un seul langage, contrats et modèles partagés.
- Binaire agent plus volumineux qu'en Go, sans impact pratique.
- Support natif systemd (`UseSystemd`) et services Windows (`UseWindowsService`).

## Alternatives écartées

- **Go pour l'agent** : binaire plus léger, mais deux langages à maintenir.
