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

### Précisions (10b-2, 2026-12-14)

- **Pas d'URL** : le paquet est stocké par le serveur et téléchargé par l'agent sur son canal mTLS (`DownloadUpdate`), seulement pour sa propre mise à jour en attente. L'agent n'a besoin d'aucun accès réseau supplémentaire et le serveur ne peut pas lui faire télécharger autre chose.
- **Paquet Linux = l'exécutable single-file lui-même**, remplacé par renommage atomique ; paquet Windows = le MSI de l'agent, installé par `msiexec` en silence.
- **La garde** : une copie de l'exécutable en cours, lancée hors du service (`systemd-run` sous Linux, processus détaché sous Windows), installe, attend la validation et remet cette même copie en cas d'échec. La validation est écrite par la nouvelle version dans `update-state.json` à son premier `Welcome` ; le serveur la déduit aussi de la version annoncée dans `Hello`. Délai de retour arrière : `updates.rollbackAfterMinutes` (10 min, de 2 à 60).
- **Écart Windows assumé** : le retour arrière remet l'exécutable de l'agent sans désinstaller le MSI ; la base MSI affiche la nouvelle version jusqu'à la prochaine mise à jour ou réparation.
- **Mise à jour activée par défaut** (`allowRemoteUpdate` vrai) : seul un paquet signé par la clé hors ligne de la marque peut s'installer, et un agent sans clé refuse tout.

## Conséquences

- Compromettre le serveur ne suffit pas à distribuer un binaire.
- La perte de la clé de signature impose de redistribuer manuellement des agents avec une nouvelle clé publique : procédure dans `OPERATIONS.md`.
- Sous Windows, le MSI est en plus signé Authenticode si un certificat est fourni.

## Alternatives écartées

- **Confiance dans le canal mTLS seul** : un serveur compromis pourrait pousser n'importe quoi.
- **Pas de mise à jour à distance** : maintenance pénible au-delà de quelques machines.

## Complément 10b-3 : déploiement par vagues

Le déploiement d'un paquet à plusieurs agents est piloté par le serveur, sans rien changer au protocole : chaque cible reçoit un `UpdateAgent` ordinaire, après le même contrôle du second facteur (demandé une seule fois pour tout le déploiement). Le serveur avance par vagues (agent pilote d'abord) et s'arrête au premier échec par défaut, ce qui limite l'étendue d'un paquet défectueux ; l'agent reste seul juge de la signature et du retour arrière. Un agent hors ligne ou occupé est ignoré plutôt que compté en échec, pour qu'un poste éteint ne bloque pas un parc entier.
