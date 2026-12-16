# Client macOS

> **Prévu (phase 11), pas encore développé.** Ce document est une spécification : aucune version de BackupHub ne fournit d'agent macOS à ce jour.

Même agent que Linux et Windows (.NET 10, `osx-arm64` et `osx-x64`), avec un client de barre de menus partagé avec Windows.

## Composants

| Élément | Rôle | Contexte |
|---|---|---|
| **Agent** | Connexion au serveur, sauvegardes, navigation | **LaunchDaemon** (`/Library/LaunchDaemons/<id-marque>.agent.plist`), exécuté en root |
| **Client de barre de menus** | État, notifications, « Sauvegarder maintenant », ouvrir la console | **LaunchAgent** dans la session utilisateur |
| restic, rclone | Moteur | Binaires `darwin` épinglés et vérifiés |

Le client de barre de menus est le **même projet Avalonia que le client Windows** (`BackupHub.Tray`, ADR-0010) : mêmes écrans, mêmes états d'icône, même protocole IPC. Seul le transport change : **socket Unix** (`/var/run/<id-marque>/agent.sock`, propriétaire root, groupe `staff`, droits `0660`) au lieu du named pipe. L'identité de l'appelant est vérifiée par `getpeereid`.

## Particularités macOS

- **Accès complet au disque (TCC)** : macOS interdit à tout processus, même root, de lire les dossiers protégés (Documents, Bureau, Mail, Photos...) sans autorisation explicite. Après installation, l'utilisateur doit ajouter l'agent dans **Réglages Système > Confidentialité et sécurité > Accès complet au disque**. Le client de barre de menus détecte l'absence d'autorisation, l'affiche clairement et ouvre directement le bon panneau. En parc géré, un profil MDM (PPPC) peut l'accorder.
- **Fichiers ouverts** : pas d'équivalent VSS dans restic sous macOS ; les fichiers en cours d'écriture sont signalés dans le rapport.
- **Racines par défaut proposées** : `/Users`, `/Applications` exclu, `/Library` exclu.
- Le navigateur de fichiers distant fonctionne comme sur Linux, dans les racines autorisées.

## Installeur

- Paquet **`.pkg`** (pkgbuild/productbuild) installant agent, outils, LaunchDaemon et LaunchAgent, avec script post-installation d'enrôlement :

```bash
sudo installer -pkg BackupHub-Agent.pkg -target /
sudo /usr/local/<marque>/bin/<binaire> init --config <agent.json> --server https://<ip-ou-domaine>:9443 --ca-fingerprint <empreinte-CA>
# Le jeton n'est jamais un argument : il est lu sur l'entrée standard
printf '%s\n' '<jeton>' | sudo /usr/local/<marque>/bin/<binaire> enroll --config <agent.json> --token-stdin
```

- **Signature Developer ID et notarisation** Apple fortement recommandées : sans elles, Gatekeeper bloque l'installation et l'utilisateur doit l'autoriser manuellement dans Réglages Système. Le pipeline prévoit l'étape, activée si la marque fournit ses identifiants Apple.
- Désinstallation par script fourni (`uninstall.sh`), conservation optionnelle des données.
- Noms, identifiants de bundle et icônes issus du fichier de marque de construction.

## Critères de qualité

- Agent enrôlé et en ligne sur Apple Silicon et Intel.
- Sans « Accès complet au disque » : message explicite dans la barre de menus et dans l'UI centrale, pas d'échec silencieux.
- Avec autorisation : sauvegarde et restauration d'un dossier de `~/Documents` réussies.
- Un utilisateur non administrateur ne peut pas déclencher `RunJobNow` quand `tray.allowRunNow = admins`.
