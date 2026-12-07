# ADR-0012 : Interface accessible directement sur IP:port, reverse proxy optionnel

- **Statut** : Accepté
- **Date** : 2026-12-07

## Contexte

L'outil doit s'installer n'importe où. Beaucoup d'installations n'ont ni nom de domaine ni reverse proxy au départ ; l'administrateur veut pouvoir ouvrir `http(s)://IP:port` et ajouter son propre proxy ensuite s'il le souhaite.

## Décision

- Kestrel sert l'UI et l'API directement : **HTTPS sur 8443** (certificat auto-signé généré au premier démarrage, ou certificat fourni) et **HTTP sur 8080** (redirection vers HTTPS par défaut, désactivable).
- **Mode HTTP pur** possible sur option explicite (`AllowInsecureHttp`), pour un réseau de confiance ou un proxy qui termine TLS, avec bandeau d'avertissement permanent.
- Reverse proxy optionnel, déclaré via `TrustedProxies` pour l'interprétation des en-têtes `X-Forwarded-*`.
- Canal agents sur **9443**, certificat émis par la CA interne avec SAN IP/DNS ; les agents vérifient l'empreinte de la CA fournie avec le jeton.

## Conséquences

- Fonctionne immédiatement après `docker compose up`, sans DNS.
- Avertissement de certificat dans le navigateur en mode auto-signé (empreinte vérifiable dans les logs).
- En mode HTTP pur : cookie de session sans `Secure`, passkeys indisponibles (WebAuthn exige un contexte sécurisé), API presse-papiers à remplacer par un repli.
- Le flux OAuth Google intégré exige HTTPS sur un nom de domaine ; en accès par IP, l'UI utilise le mode `rclone authorize`.

## Alternatives écartées

- **Reverse proxy obligatoire** : complexifie l'installation et contredit le besoin.
- **HTTP seul par défaut** : expose identifiants et codes TOTP en clair sur le réseau.
