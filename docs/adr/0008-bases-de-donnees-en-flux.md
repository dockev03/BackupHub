# ADR-0008 : Sauvegarde des bases de données en flux, commandes construites par l'agent

- **Statut** : Accepté
- **Date** : 2026-12-07

## Contexte

Copier les fichiers d'une base en cours d'écriture produit des sauvegardes potentiellement non restaurables. Les hooks génériques imposent à chaque utilisateur d'écrire ses scripts de dump. La plupart des bases d'un homelab tournent dans des conteneurs Docker.

## Décision

- Type de source `Database` natif : l'agent lance l'outil de dump officiel du moteur et en transmet la sortie à `restic backup --stdin-from-command`, sans fichier temporaire.
- Le serveur envoie uniquement des **paramètres validés** ; l'agent construit la commande à partir de modèles internes et la lance sans shell.
- Mode Docker : `docker exec` dans le conteneur, identifiants lus localement dans l'environnement du conteneur quand c'est possible.
- Intégration Docker désactivée par défaut, activée localement.

## Conséquences

- Restic ≥ 0.17 requis.
- Un snapshot par base, restauration ciblée simple.
- Les secrets de bases en mode conteneur ne quittent jamais la machine.
- L'agent doit maintenir un modèle de commande par moteur et version majeure.

## Alternatives écartées

- **Hooks génériques uniquement** : laisse la complexité à l'utilisateur, aucune restauration guidée.
- **Dump vers fichier puis sauvegarde du fichier** : double l'espace disque, laisse des dumps en clair sur disque.
