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

### Précisions (10b-1, 2026-12-14)

- **Format minisign**, pour que le propriétaire de la marque signe avec un outil standard (`minisign`, ISC, utilisé hors ligne, jamais distribué) sans outil maison. Seules les signatures pré-hachées (`ED` : Ed25519 de l'empreinte BLAKE2b-512, format par défaut depuis minisign 0.11) sont acceptées ; elles se vérifient en lisant le paquet une seule fois.
- **Commentaire de confiance** `product=<serviceName> version=X.Y.Z rid=<rid>`, couvert par la signature globale : il lie le paquet à une marque, une plateforme et une version, ce qui empêche le rejeu d'un ancien paquet signé et l'envoi du paquet d'une autre plateforme. `deploy/agent/sign-package.sh` l'écrit.
- **Clés dans `agent-brand.json`** (`updatePublicKey`, `updatePublicKeyNext` pour la rotation), validées par le build et embarquées en métadonnées de l'assembly. Un agent sans clé refuse toute mise à jour : c'est le cas de la marque par défaut jusqu'à sa première release signée.
- **Implémentation** : BouncyCastle.Cryptography (MIT) dans l'agent pour Ed25519 et BLAKE2b, absents de .NET 10. Le binaire de l'agent grossit de quelques Mo (il n'est pas élagué).

## Conséquences

- Compromettre le serveur ne suffit pas à distribuer un binaire.
- La perte de la clé de signature impose de redistribuer manuellement des agents avec une nouvelle clé publique : procédure dans `OPERATIONS.md`.
- Sous Windows, le MSI est en plus signé Authenticode si un certificat est fourni.

## Alternatives écartées

- **Confiance dans le canal mTLS seul** : un serveur compromis pourrait pousser n'importe quoi.
- **Pas de mise à jour à distance** : maintenance pénible au-delà de quelques machines.
