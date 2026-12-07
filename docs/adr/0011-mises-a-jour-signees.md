# ADR-0011 : Mises à jour des agents par paquets signés

- **Statut** : Accepté
- **Date** : 2026-12-07

## Contexte

Mettre à jour les agents depuis l'UI (F41) revient à permettre au serveur de faire exécuter un nouveau binaire en root/SYSTEM sur toutes les machines. Un serveur compromis ne doit pas pouvoir pousser un binaire malveillant.

## Décision

- Les paquets sont signés par une **clé hors ligne** du propriétaire de la marque (Ed25519 / minisign), jamais présente sur le serveur.
- La clé publique est embarquée dans l'agent à la construction.
- L'agent vérifie signature, somme et version avant installation ; retour automatique en cas d'échec de reconnexion.
- Mise à jour à distance désactivable localement (`updates.allowRemoteUpdate`).

## Conséquences

- Compromettre le serveur ne suffit pas à distribuer un binaire.
- La perte de la clé de signature impose de redistribuer manuellement des agents avec une nouvelle clé publique : procédure dans `OPERATIONS.md`.
- Sous Windows, le MSI est en plus signé Authenticode si un certificat est fourni.

## Alternatives écartées

- **Confiance dans le canal mTLS seul** : un serveur compromis pourrait pousser n'importe quoi.
- **Pas de mise à jour à distance** : maintenance pénible au-delà de quelques machines.
